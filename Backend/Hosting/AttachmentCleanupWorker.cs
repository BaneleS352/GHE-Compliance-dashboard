using Backend.Integrations;
using Npgsql;

namespace Backend.Hosting;

/// <summary>
/// Durable attachment cleanup worker. A short transaction claims due rows with
/// `FOR UPDATE SKIP LOCKED` and a per-claim token; blob deletion happens after
/// that transaction commits; completion is a compare-and-set in a second short
/// transaction. Stale leases are recovered, retries are bounded (five
/// automatic attempts with exponential backoff), and exhausted jobs remain in
/// PostgreSQL for reconciliation. Safe with multiple API instances.
/// </summary>
public sealed class AttachmentCleanupWorker(
    NpgsqlDataSource dataSource,
    IAttachmentStorage storage,
    WorkerStatusRegistry statusRegistry,
    ILogger<AttachmentCleanupWorker> logger) : BackgroundService
{
    private const int BatchSize = 10;
    private const int MaxAttempts = 5;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LeaseTimeout = TimeSpan.FromMinutes(15);

    private readonly WorkerStatus _status = statusRegistry.Get("attachment-cleanup");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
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
                    "Attachment cleanup worker cycle failed {ErrorCode} {ExceptionType}",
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
                // Remaining rows keep their lease and are recovered after
                // expiry; the in-flight delete below is allowed to finish.
                break;
            }

            var deleted = await storage.DeleteAsync(item.Reference, CancellationToken.None);
            var recorded = await CompleteAsync(item, token, deleted, stoppingToken);
            if (!recorded)
            {
                logger.LogWarning("Attachment cleanup completion skipped {ReasonCode}", "lease_lost");
                continue;
            }

            if (deleted)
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

    private async Task<long> RecoverStaleLeasesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var recover = new NpgsqlCommand(
            """
            UPDATE "AttachmentCleanupOutbox"
            SET status = 'pending', "lockedAt" = NULL, "lockedBy" = NULL, "updatedAt" = now()
            WHERE status = 'processing' AND "lockedAt" < now() - $1
            """, connection);
        recover.Parameters.AddWithValue(LeaseTimeout);
        var recovered = await recover.ExecuteNonQueryAsync(cancellationToken);
        if (recovered > 0)
        {
            logger.LogWarning("Recovered {Count} stale attachment cleanup leases.", recovered);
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
               FROM "AttachmentCleanupOutbox" WHERE status IN ('pending', 'retry')),
              (SELECT COUNT(*)::bigint FROM "AttachmentCleanupOutbox"
               WHERE status = 'retry' AND "attemptCount" >= $1)
            """, connection);
        command.Parameters.AddWithValue(MaxAttempts);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            _status.RecordQueue(reader.IsDBNull(0) ? null : reader.GetDouble(0), reader.GetInt64(1));
        }
    }

    internal async Task<List<ClaimedCleanup>> ClaimBatchAsync(string claimToken, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var claim = new NpgsqlCommand(
            """
            WITH due AS (
                SELECT id
                FROM "AttachmentCleanupOutbox"
                WHERE status IN ('pending', 'retry') AND "nextAttemptAt" <= now()
                  AND "attemptCount" < $3
                ORDER BY "nextAttemptAt" ASC, "createdAt" ASC
                LIMIT $2
                FOR UPDATE SKIP LOCKED
            )
            UPDATE "AttachmentCleanupOutbox" o
            SET status = 'processing', "lockedAt" = now(), "lockedBy" = $1, "updatedAt" = now()
            FROM due
            WHERE o.id = due.id
            RETURNING o.id, o."storageReference"
            """, connection, transaction);
        claim.Parameters.AddWithValue(claimToken);
        claim.Parameters.AddWithValue(BatchSize);
        claim.Parameters.AddWithValue(MaxAttempts);

        var claimed = new List<ClaimedCleanup>();
        await using (var reader = await claim.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                claimed.Add(new ClaimedCleanup(reader.GetInt64(0), reader.GetString(1)));
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return claimed;
    }

    internal async Task<bool> CompleteAsync(
        ClaimedCleanup item, string claimToken, bool deleted, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        int affected;
        if (deleted)
        {
            await using var success = new NpgsqlCommand(
                """
                DELETE FROM "AttachmentCleanupOutbox"
                WHERE id = $1 AND status = 'processing' AND "lockedBy" = $2
                """, connection, transaction);
            success.Parameters.AddWithValue(item.Id);
            success.Parameters.AddWithValue(claimToken);
            affected = await success.ExecuteNonQueryAsync(cancellationToken);
        }
        else
        {
            // Bounded exponential backoff from 5 seconds, capped at 6 hours,
            // computed from the pre-increment attempt count. Exhausted rows
            // stay in 'retry' with attemptCount = MaxAttempts (the schema's
            // allowed value set), so the claim predicate excludes them and
            // they remain for reconciliation, exactly like the retired worker.
            await using var retry = new NpgsqlCommand(
                """
                UPDATE "AttachmentCleanupOutbox"
                SET "attemptCount" = "attemptCount" + 1,
                    status = 'retry',
                    "nextAttemptAt" = CASE WHEN "attemptCount" + 1 >= $3
                        THEN "nextAttemptAt"
                        ELSE now() + make_interval(secs => LEAST(21600, 5 * power(2, LEAST("attemptCount", 12)))::int)
                    END,
                    "lastErrorCode" = 'blob_delete_failed',
                    "lockedAt" = NULL, "lockedBy" = NULL, "updatedAt" = now()
                WHERE id = $1 AND status = 'processing' AND "lockedBy" = $2
                """, connection, transaction);
            retry.Parameters.AddWithValue(item.Id);
            retry.Parameters.AddWithValue(claimToken);
            retry.Parameters.AddWithValue(MaxAttempts);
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

internal sealed record ClaimedCleanup(long Id, string Reference);
