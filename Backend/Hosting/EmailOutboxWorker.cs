using System.Net;
using Backend.Configuration;
using System.Net.Mail;
using Backend.Database;
using Npgsql;

namespace Backend.Hosting;

/// <summary>
/// SMTP sender ported from the Node email delivery: TLS verification cannot
/// be disabled, credentials are never logged, and message contents stay out
/// of logs/telemetry.
/// </summary>
public sealed class SmtpEmailSender(IConfiguration configuration) : IEmailSender
{
    public bool Enabled =>
        !string.IsNullOrWhiteSpace(configuration[AppSettings.SmtpHost]) &&
        !string.IsNullOrWhiteSpace(configuration[AppSettings.SmtpFrom]);

    public async Task<string?> SendAsync(
        string recipientEmail, string subject, string body, CancellationToken cancellationToken)
    {
        var host = configuration[AppSettings.SmtpHost]!;
        var from = configuration[AppSettings.SmtpFrom]!;
        var port = int.TryParse(configuration[AppSettings.SmtpPort], out var parsedPort) ? parsedPort : 587;
        var username = configuration[AppSettings.SmtpUsername];
        var password = configuration[AppSettings.SmtpPassword];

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
/// Durable email outbox worker. Claim, external send, and completion are
/// three separate steps: the claim and the completion each run in a short
/// transaction that ends before/after the SMTP call, so a slow provider never
/// holds row locks or a pooled connection. Leases are recovered after expiry,
/// and completion is a compare-and-set on the claim token so a stale worker
/// cannot overwrite a newer claim. Delivery is at-least-once (SMTP cannot be
/// exactly-once across a send/acknowledge boundary).
/// </summary>
public sealed class EmailOutboxWorker(
    NpgsqlDataSource dataSource,
    IEmailSender sender,
    WorkerStatusRegistry statusRegistry,
    ILogger<EmailOutboxWorker> logger) : BackgroundService
{
    private const int BatchSize = 10;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LeaseTimeout = TimeSpan.FromMinutes(15);

    private readonly WorkerStatus _status = statusRegistry.Get("email-outbox");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!sender.Enabled)
        {
            _status.RecordDisabled();
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunCycleAsync(stoppingToken);
                _status.RecordSuccessfulPoll(DateTimeOffset.UtcNow);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _status.RecordFailure();
                logger.LogWarning(
                    "Email outbox worker cycle failed {ErrorCode} {ExceptionType}",
                    SafeErrorCode(exception),
                    exception.GetType().Name);
            }

            try
            {
                await Task.Delay(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task RunCycleAsync(CancellationToken stoppingToken)
    {
        var recovered = await RecoverStaleLeasesAsync(stoppingToken);
        await RecordQueueAsync(stoppingToken);
        var token = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";
        var claimed = await ClaimBatchAsync(token, stoppingToken);
        if (claimed.Count == 0)
        {
            _status.RecordBatchCompleted(DateTimeOffset.UtcNow, 0, 0, recovered);
            return;
        }

        var completed = 0;
        var failed = 0;
        foreach (var item in claimed)
        {
            if (stoppingToken.IsCancellationRequested)
            {
                // Stop starting new sends; the remaining rows keep their lease
                // and are recovered after expiry. An in-flight send below is
                // deliberately allowed to finish (bounded by the SMTP timeout).
                break;
            }

            var errorCode = await sender.SendAsync(
                item.Email, item.Subject, item.Body, CancellationToken.None);
            var recorded = await CompleteAsync(item, token, errorCode, stoppingToken);
            if (!recorded)
            {
                // Lease lost (recovered elsewhere): never overwrite newer state.
                logger.LogWarning("Email outbox completion skipped {ReasonCode}", "lease_lost");
                continue;
            }

            if (errorCode is null)
            {
                completed++;
            }
            else
            {
                failed++;
            }
        }

        _status.RecordBatchCompleted(DateTimeOffset.UtcNow, completed, failed, recovered);
    }

    internal async Task<long> RecoverStaleLeasesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var recover = new NpgsqlCommand(
            """
            UPDATE "EmailOutbox"
            SET status = 'pending', "lockedAt" = NULL, "lockedBy" = NULL, "updatedAt" = now()
            WHERE status = 'processing' AND "lockedAt" < now() - $1
            """, connection);
        recover.Parameters.AddWithValue(LeaseTimeout);
        var recovered = await recover.ExecuteNonQueryAsync(cancellationToken);
        if (recovered > 0)
        {
            logger.LogWarning("Recovered {Count} stale email outbox leases.", recovered);
        }

        return recovered;
    }

    private async Task RecordQueueAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT
              (SELECT EXTRACT(EPOCH FROM now() - MIN("nextAttemptAt"))::double precision
               FROM "EmailOutbox" WHERE status = 'pending'),
              (SELECT COUNT(*)::bigint FROM "EmailOutbox" WHERE status = 'failed')
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            _status.RecordQueue(reader.IsDBNull(0) ? null : reader.GetDouble(0), reader.GetInt64(1));
        }
    }

    internal async Task<List<ClaimedEmail>> ClaimBatchAsync(string claimToken, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var claim = new NpgsqlCommand(
            """
            WITH due AS (
                SELECT id
                FROM "EmailOutbox"
                WHERE status = 'pending' AND "nextAttemptAt" <= now()
                  AND "attemptCount" < "maxAttempts"
                ORDER BY "nextAttemptAt" ASC, "createdAt" ASC
                LIMIT $2
                FOR UPDATE SKIP LOCKED
            )
            UPDATE "EmailOutbox" o
            SET status = 'processing', "attemptCount" = o."attemptCount" + 1,
                "lockedAt" = now(), "lockedBy" = $1, "updatedAt" = now()
            FROM due
            WHERE o.id = due.id
            RETURNING o.id, o."recipientEmail", o.subject, o.body, o."attemptCount", o."maxAttempts"
            """, connection, transaction);
        claim.Parameters.AddWithValue(claimToken);
        claim.Parameters.AddWithValue(BatchSize);

        var claimed = new List<ClaimedEmail>();
        await using (var reader = await claim.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                claimed.Add(new ClaimedEmail(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3)));
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return claimed;
    }

    internal async Task<bool> CompleteAsync(
        ClaimedEmail item, string claimToken, string? errorCode, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        int affected;
        if (errorCode is null)
        {
            await using var success = new NpgsqlCommand(
                """
                UPDATE "EmailOutbox"
                SET status = 'sent', "sentAt" = now(), "lockedAt" = NULL, "lockedBy" = NULL,
                    "lastErrorCode" = NULL, "updatedAt" = now()
                WHERE id = $1 AND status = 'processing' AND "lockedBy" = $2
                """, connection, transaction);
            success.Parameters.AddWithValue(item.Id);
            success.Parameters.AddWithValue(claimToken);
            affected = await success.ExecuteNonQueryAsync(cancellationToken);
        }
        else
        {
            // The claim already counted this attempt; a completed failure only
            // decides between another retry and the terminal state.
            await using var retry = new NpgsqlCommand(
                """
                UPDATE "EmailOutbox"
                SET status = CASE WHEN "attemptCount" >= "maxAttempts" THEN 'failed' ELSE 'pending' END,
                    "nextAttemptAt" = CASE WHEN "attemptCount" >= "maxAttempts"
                        THEN "nextAttemptAt"
                        ELSE now() + make_interval(secs => LEAST(3600, 30 * power(2, LEAST("attemptCount" - 1, 7)))::int)
                    END,
                    "lastErrorCode" = $3,
                    "lockedAt" = NULL, "lockedBy" = NULL, "updatedAt" = now()
                WHERE id = $1 AND status = 'processing' AND "lockedBy" = $2
                """, connection, transaction);
            retry.Parameters.AddWithValue(item.Id);
            retry.Parameters.AddWithValue(claimToken);
            retry.Parameters.AddWithValue(errorCode);
            affected = await retry.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return affected == 1;
    }

    private static string SafeErrorCode(Exception exception) => exception switch
    {
        NpgsqlException { SqlState: { Length: > 0 } sqlState } => sqlState,
        _ => exception.GetType().Name,
    };
}

internal sealed record ClaimedEmail(long Id, string Email, string Subject, string Body);
