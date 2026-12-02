using Backend.Integrations;
using Npgsql;

namespace Backend.Hosting;

/// <summary>
/// Durable attachment cleanup worker ported from
/// <c>services/attachmentCleanupWorker.ts</c>: claims due rows with
/// `FOR UPDATE SKIP LOCKED`, recovers stale locks, deletes blobs, and records
/// bounded exponential retries (five automatic attempts; exhausted jobs remain
/// in PostgreSQL for reconciliation). Runs inside the API process by decision
/// (plan §Phase 8) and is safe with multiple API instances.
/// </summary>
public sealed class AttachmentCleanupWorker(
    NpgsqlDataSource dataSource,
    IAttachmentStorage storage,
    ILogger<AttachmentCleanupWorker> logger) : BackgroundService
{
    private const int BatchSize = 10;
    private const int MaxAttempts = 5;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LeaseTimeout = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessBatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                // Sanitized failure only; the outbox records authoritative state.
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
            SELECT id, "storageReference", "attemptCount"
            FROM "AttachmentCleanupOutbox"
            WHERE status = 'pending' AND "nextAttemptAt" <= now()
            ORDER BY "nextAttemptAt" ASC
            LIMIT $1
            FOR UPDATE SKIP LOCKED
            """;
        var claimed = new List<(long Id, string Reference, int Attempts)>();
        await using (var claim = new NpgsqlCommand(claimSql, connection, transaction))
        {
            claim.Parameters.AddWithValue(BatchSize);
            await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                claimed.Add((reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2)));
            }
        }

        var workerId = Environment.MachineName + ":" + Environment.ProcessId;
        foreach (var (id, reference, attempts) in claimed)
        {
            await using (var lockRow = new NpgsqlCommand(
                """
                UPDATE "AttachmentCleanupOutbox"
                SET status = 'processing', "lockedAt" = now(), "lockedBy" = $1
                WHERE id = $2
                """, connection, transaction))
            {
                lockRow.Parameters.AddWithValue(workerId);
                lockRow.Parameters.AddWithValue(id);
                await lockRow.ExecuteNonQueryAsync(cancellationToken);
            }

            var deleted = await storage.DeleteAsync(reference, CancellationToken.None);
            if (deleted)
            {
                await using var success = new NpgsqlCommand(
                    "DELETE FROM \"AttachmentCleanupOutbox\" WHERE id = $1", connection, transaction);
                success.Parameters.AddWithValue(id);
                await success.ExecuteNonQueryAsync(cancellationToken);
                logger.LogInformation("Attachment cleanup succeeded (opaque reference reconciled).");
            }
            else
            {
                await ScheduleRetryAsync(connection, transaction, id, attempts + 1, cancellationToken);
            }
        }

        await transaction.CommitAsync(cancellationToken);

        // Stale-lock recovery happens outside the claim transaction so a
        // crashed worker's leases are reclaimed after the lease window.
        await using (var recover = new NpgsqlCommand(
            """
            UPDATE "AttachmentCleanupOutbox"
            SET status = 'pending', "lockedAt" = NULL, "lockedBy" = NULL
            WHERE status = 'processing' AND "lockedAt" < now() - $1
            """, connection))
        {
            recover.Parameters.AddWithValue(LeaseTimeout);
            var recovered = await recover.ExecuteNonQueryAsync(CancellationToken.None);
            if (recovered > 0)
            {
                logger.LogWarning("Recovered {Count} stale attachment cleanup leases.", recovered);
            }
        }
    }

    private static async Task ScheduleRetryAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long id, int attempt,
        CancellationToken cancellationToken)
    {
        if (attempt >= MaxAttempts)
        {
            await using var fail = new NpgsqlCommand(
                """
                UPDATE "AttachmentCleanupOutbox"
                SET status = 'failed', "lastErrorCode" = 'max_attempts_exhausted',
                    "lockedAt" = NULL, "lockedBy" = NULL
                WHERE id = $1
                """, connection, transaction);
            fail.Parameters.AddWithValue(id);
            await fail.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        // Bounded exponential backoff: 30s * 2^(attempt-1), capped at 1 hour.
        var backoff = TimeSpan.FromSeconds(30 * Math.Pow(2, Math.Min(attempt - 1, 7)));
        if (backoff > TimeSpan.FromHours(1))
        {
            backoff = TimeSpan.FromHours(1);
        }

        await using var retry = new NpgsqlCommand(
            """
            UPDATE "AttachmentCleanupOutbox"
            SET status = 'pending', "attemptCount" = $1,
                "nextAttemptAt" = now() + make_interval(secs => $2),
                "lastErrorCode" = 'blob_delete_failed',
                "lockedAt" = NULL, "lockedBy" = NULL
            WHERE id = $3
            """, connection, transaction);
        retry.Parameters.AddWithValue(attempt);
        retry.Parameters.AddWithValue(backoff.TotalSeconds);
        retry.Parameters.AddWithValue(id);
        await retry.ExecuteNonQueryAsync(cancellationToken);
    }
}
