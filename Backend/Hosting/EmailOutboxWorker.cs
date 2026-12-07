using System.Net;
using System.Net.Mail;
using Backend.Database;
using Npgsql;

namespace Backend.Hosting;

/// <summary>
/// SMTP sender ported from the Node email delivery: TLS verification cannot
/// be disabled, credentials are never logged, and message contents stay out
/// of logs/telemetry.
/// </summary>
public sealed class SmtpEmailSender(IConfiguration configuration)
{
    public bool Enabled =>
        !string.IsNullOrWhiteSpace(configuration["SMTP_HOST"]) &&
        !string.IsNullOrWhiteSpace(configuration["SMTP_FROM"]);

    public async Task<string?> SendAsync(
        string recipientEmail, string subject, string body, CancellationToken cancellationToken)
    {
        var host = configuration["SMTP_HOST"]!;
        var from = configuration["SMTP_FROM"]!;
        var port = int.TryParse(configuration["SMTP_PORT"], out var parsedPort) ? parsedPort : 587;
        var username = configuration["SMTP_USERNAME"];
        var password = configuration["SMTP_PASSWORD"];

        if (!string.IsNullOrEmpty(username) != !string.IsNullOrEmpty(password))
        {
            throw DomainException.Unavailable("smtp_config_invalid", "SMTP username and password must be paired");
        }

        using var client = new SmtpClient(host, port)
        {
            EnableSsl = true,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            UseDefaultCredentials = false,
            Credentials = string.IsNullOrEmpty(username)
                ? null
                : new NetworkCredential(username, password),
            Timeout = 30_000,
        };

        using var message = new MailMessage(from, recipientEmail, subject, body)
        {
            BodyEncoding = System.Text.Encoding.UTF8,
            SubjectEncoding = System.Text.Encoding.UTF8,
            BodyTransferEncoding = System.Net.Mime.TransferEncoding.EightBit,
            IsBodyHtml = false,
        };

        try
        {
            await client.SendMailAsync(message, cancellationToken);
            return null;
        }
        catch (SmtpFailedRecipientsException)
        {
            return "smtp_recipient_failed";
        }
        catch (SmtpException)
        {
            // Sanitized code only: never the server response or credentials.
            return "smtp_send_failed";
        }
    }
}

/// <summary>
/// Durable email outbox worker ported from <c>services/emailOutboxWorker.ts</c>:
/// claims due rows with `FOR UPDATE SKIP LOCKED`, locks/recovers stale
/// processing rows, delivers through SMTP, and records sent/retry/failed
/// state with bounded exponential backoff. Delivery is at-least-once.
/// </summary>
public sealed class EmailOutboxWorker(
    NpgsqlDataSource dataSource,
    SmtpEmailSender sender,
    ILogger<EmailOutboxWorker> logger) : BackgroundService
{
    private const int BatchSize = 20;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LeaseTimeout = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (sender.Enabled)
                {
                    await ProcessBatchAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                // Sanitized failure only.
            }

            await Task.Delay(PollInterval, stoppingToken);
        }
    }

    private async Task ProcessBatchAsync(CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        const string claimSql = """
            SELECT id, "recipientEmail", subject, body, "attemptCount"
            FROM "EmailOutbox"
            WHERE status = 'pending' AND "nextAttemptAt" <= now()
            ORDER BY "nextAttemptAt" ASC, "createdAt" ASC
            LIMIT $1
            FOR UPDATE SKIP LOCKED
            """;
        var claimed = new List<(long Id, string Email, string Subject, string Body, int Attempts)>();
        await using (var claim = new NpgsqlCommand(claimSql, connection, transaction))
        {
            claim.Parameters.AddWithValue(BatchSize);
            await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                claimed.Add((
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetInt32(4)));
            }
        }

        var workerId = Environment.MachineName + ":" + Environment.ProcessId;
        foreach (var (id, email, subject, body, attempts) in claimed)
        {
            await using (var lockRow = new NpgsqlCommand(
                """
                UPDATE "EmailOutbox"
                SET status = 'processing', "lockedAt" = now(), "lockedBy" = $1
                WHERE id = $2
                """, connection, transaction))
            {
                lockRow.Parameters.AddWithValue(workerId);
                lockRow.Parameters.AddWithValue(id);
                await lockRow.ExecuteNonQueryAsync(cancellationToken);
            }

            var errorCode = await sender.SendAsync(email, subject, body, CancellationToken.None);
            if (errorCode is null)
            {
                await using var success = new NpgsqlCommand(
                    """
                    UPDATE "EmailOutbox"
                    SET status = 'sent', "sentAt" = now(), "lockedAt" = NULL, "lockedBy" = NULL,
                        "lastErrorCode" = NULL
                    WHERE id = $1
                    """, connection, transaction);
                success.Parameters.AddWithValue(id);
                await success.ExecuteNonQueryAsync(cancellationToken);
            }
            else
            {
                await ScheduleRetryAsync(connection, transaction, id, attempts + 1, errorCode, cancellationToken);
            }
        }

        await transaction.CommitAsync(cancellationToken);

        // Recover stale leases from crashed workers.
        await using (var recover = new NpgsqlCommand(
            """
            UPDATE "EmailOutbox"
            SET status = 'pending', "lockedAt" = NULL, "lockedBy" = NULL
            WHERE status = 'processing' AND "lockedAt" < now() - $1
            """, connection))
        {
            recover.Parameters.AddWithValue(LeaseTimeout);
            var recovered = await recover.ExecuteNonQueryAsync(CancellationToken.None);
            if (recovered > 0)
            {
                logger.LogWarning("Recovered {Count} stale email outbox leases.", recovered);
            }
        }
    }

    private static async Task ScheduleRetryAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long id, int attempt,
        string errorCode, CancellationToken cancellationToken)
    {
        var maxAttempts = 5;
        await using (var readMax = new NpgsqlCommand(
            "SELECT \"maxAttempts\" FROM \"EmailOutbox\" WHERE id = $1", connection, transaction))
        {
            readMax.Parameters.AddWithValue(id);
            maxAttempts = (await readMax.ExecuteScalarAsync(cancellationToken) as int?) ?? 5;
        }

        if (attempt >= maxAttempts)
        {
            await using var fail = new NpgsqlCommand(
                """
                UPDATE "EmailOutbox"
                SET status = 'failed', "lastErrorCode" = $1,
                    "lockedAt" = NULL, "lockedBy" = NULL
                WHERE id = $2
                """, connection, transaction);
            fail.Parameters.AddWithValue(errorCode);
            fail.Parameters.AddWithValue(id);
            await fail.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        var backoff = TimeSpan.FromSeconds(30 * Math.Pow(2, Math.Min(attempt - 1, 7)));
        if (backoff > TimeSpan.FromHours(1))
        {
            backoff = TimeSpan.FromHours(1);
        }

        await using var retry = new NpgsqlCommand(
            """
            UPDATE "EmailOutbox"
            SET status = 'pending', "attemptCount" = $1,
                "nextAttemptAt" = now() + make_interval(secs => $2),
                "lastErrorCode" = $3,
                "lockedAt" = NULL, "lockedBy" = NULL
            WHERE id = $4
            """, connection, transaction);
        retry.Parameters.AddWithValue(attempt);
        retry.Parameters.AddWithValue(backoff.TotalSeconds);
        retry.Parameters.AddWithValue(errorCode);
        retry.Parameters.AddWithValue(id);
        await retry.ExecuteNonQueryAsync(cancellationToken);
    }
}
