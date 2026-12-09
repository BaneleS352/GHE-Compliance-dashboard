using Backend.Hosting;
using Backend.Integrations;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Tests.Integration;

/// <summary>
/// PostgreSQL-backed worker fixtures for the outbox claim/complete split:
/// claims are exclusive and durable, leases are recovered, completion is a
/// compare-and-set on the claim token, and retry state is bounded. The
/// external provider call happens between the two short transactions, so a
/// claimed row never blocks another worker's claim.
/// Requires TEST_DATABASE_URL (a cluster URL with CREATEDB rights).
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed class WorkerOutboxTests
{
    private const string WorkerDb = "ghe_dotnet_worker";

    private static string? _workerUrl;
    private static NpgsqlDataSource? _dataSource;
    private static bool _clusterIgnored;
    private static string _ignoreReason = "TEST_DATABASE_URL not configured; skipping the worker fixtures.";
    private static int _dedupeCounter;

    [OneTimeSetUp]
    public async Task DeploySchemaAsync()
    {
        var clusterUrl = Environment.GetEnvironmentVariable("TEST_DATABASE_URL");
        if (string.IsNullOrWhiteSpace(clusterUrl))
        {
            _clusterIgnored = true;
            return;
        }

        NpgsqlConnectionStringBuilder cluster;
        try
        {
            var parsed = new NpgsqlConnectionStringBuilder(clusterUrl);
            if (string.IsNullOrWhiteSpace(parsed.Host))
            {
                throw new InvalidOperationException("no host");
            }

            cluster = WithDatabase(parsed, "postgres");
        }
        catch (Exception exception)
        {
            _clusterIgnored = true;
            _ignoreReason = $"TEST_DATABASE_URL is not a usable PostgreSQL URL ({exception.GetType().Name}).";
            return;
        }

        try
        {
            await using var adminConnection = await NpgsqlDataSource
                .Create(ToUrl(WithDatabase(cluster, "postgres")))
                .OpenConnectionAsync();
            await using (var drop = new NpgsqlCommand(
                $"DROP DATABASE IF EXISTS \"{WorkerDb}\" WITH (FORCE)", adminConnection))
            {
                await drop.ExecuteNonQueryAsync();
            }

            await using (var create = new NpgsqlCommand(
                $"CREATE DATABASE \"{WorkerDb}\"", adminConnection))
            {
                await create.ExecuteNonQueryAsync();
            }
        }
        catch (PostgresException exception) when (exception.SqlState == "42501")
        {
            _clusterIgnored = true;
            _ignoreReason = "TEST_DATABASE_URL credentials cannot create disposable databases (CREATEDB required).";
            return;
        }

        _workerUrl = ToUrl(WithDatabase(cluster, WorkerDb));
        _dataSource = NpgsqlDataSource.Create(_workerUrl);
        await Backend.Database.PostgresMigrationRunner.RunAsync(
            _dataSource, NullLogger.Instance, CancellationToken.None);
    }

    [SetUp]
    public async Task ResetOutboxesAsync()
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """TRUNCATE "EmailOutbox", "AttachmentCleanupOutbox" RESTART IDENTITY""", connection);
        await command.ExecuteNonQueryAsync();
    }

    [Test]
    public async Task Claim_is_exclusive_and_does_not_hold_locks_across_the_send()
    {
        await InsertEmailAsync();
        await InsertEmailAsync();
        var worker = EmailWorker(new FakeEmailSender());

        var first = await worker.ClaimBatchAsync("worker-a", CancellationToken.None);
        var second = await worker.ClaimBatchAsync("worker-b", CancellationToken.None);
        var claimedByFirst = await CountAsync(
            """SELECT count(*) FROM "EmailOutbox" WHERE status = 'processing' AND "lockedBy" = 'worker-a'""");
        Assert.Multiple(() =>
        {
            Assert.That(first, Has.Count.EqualTo(2));
            Assert.That(second, Is.Empty);
            Assert.That(claimedByFirst, Is.EqualTo(2));
        });

        // The claim transaction is closed before the external send: a new due
        // row is immediately claimable by another worker.
        await InsertEmailAsync();
        var third = await worker.ClaimBatchAsync("worker-b", CancellationToken.None);
        Assert.That(third, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Completion_requires_the_claim_token()
    {
        await InsertEmailAsync();
        var worker = EmailWorker(new FakeEmailSender());
        var claimed = (await worker.ClaimBatchAsync("worker-a", CancellationToken.None)).Single();

        Assert.That(await worker.CompleteAsync(claimed, "other-worker", null, CancellationToken.None), Is.False);
        Assert.That(await ReadEmailStatusAsync(claimed.Id), Is.EqualTo("processing"));

        Assert.That(await worker.CompleteAsync(claimed, "worker-a", null, CancellationToken.None), Is.True);
        Assert.That(await ReadEmailStatusAsync(claimed.Id), Is.EqualTo("sent"));
    }

    [Test]
    public async Task Failed_delivery_schedules_a_bounded_retry_then_terminal_failure()
    {
        await InsertEmailAsync(maxAttempts: 2);
        var worker = EmailWorker(new FakeEmailSender());

        var claimed = (await worker.ClaimBatchAsync("worker-a", CancellationToken.None)).Single();
        Assert.That(await worker.CompleteAsync(claimed, "worker-a", "smtp_send_failed", CancellationToken.None), Is.True);
        var retry = await ReadEmailRetryAsync(claimed.Id);
        Assert.Multiple(() =>
        {
            Assert.That(retry.Status, Is.EqualTo("pending"));
            Assert.That(retry.Attempts, Is.EqualTo(1));
            Assert.That(retry.ErrorCode, Is.EqualTo("smtp_send_failed"));
        });

        await ForceEmailDueAsync(claimed.Id);
        var secondClaim = (await worker.ClaimBatchAsync("worker-b", CancellationToken.None)).Single();
        Assert.That(await worker.CompleteAsync(secondClaim, "worker-b", "smtp_send_failed", CancellationToken.None), Is.True);
        Assert.That(await ReadEmailStatusAsync(claimed.Id), Is.EqualTo("failed"));
    }

    [Test]
    public async Task Stale_lease_is_recovered_and_reclaimable()
    {
        await InsertEmailAsync(status: "processing", lockedBy: "crashed-worker",
            lockedAt: DateTime.UtcNow.AddMinutes(-20));
        var worker = EmailWorker(new FakeEmailSender());

        Assert.That(await worker.RecoverStaleLeasesAsync(CancellationToken.None), Is.EqualTo(1));
        Assert.That(await ReadEmailStatusAsync(await FirstEmailIdAsync()), Is.EqualTo("pending"));
        Assert.That(await worker.ClaimBatchAsync("worker-b", CancellationToken.None), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Abandoned_email_claims_consume_the_attempt_budget()
    {
        // Final successful claim is still accepted at the cap.
        await InsertEmailAsync(maxAttempts: 2);
        var worker = EmailWorker(new FakeEmailSender());
        var first = (await worker.ClaimBatchAsync("worker-a", CancellationToken.None)).Single();
        await ExpireLeaseAsync("EmailOutbox", first.Id);
        Assert.That(await worker.RecoverStaleLeasesAsync(CancellationToken.None), Is.EqualTo(1));
        var second = (await worker.ClaimBatchAsync("worker-b", CancellationToken.None)).Single();
        Assert.That(await worker.CompleteAsync(second, "worker-b", null, CancellationToken.None), Is.True);
        Assert.That(await ReadEmailStatusAsync(second.Id), Is.EqualTo("sent"));

        // Repeated abandonment reaches the ceiling and stops automatic claims.
        await InsertEmailAsync(maxAttempts: 2);
        var abandoned = (await worker.ClaimBatchAsync("worker-a", CancellationToken.None)).Single();
        await ExpireLeaseAsync("EmailOutbox", abandoned.Id);
        await worker.RecoverStaleLeasesAsync(CancellationToken.None);
        var reclaimed = (await worker.ClaimBatchAsync("worker-b", CancellationToken.None)).Single();
        await ExpireLeaseAsync("EmailOutbox", reclaimed.Id);
        await worker.RecoverStaleLeasesAsync(CancellationToken.None);
        Assert.That(await worker.ClaimBatchAsync("worker-c", CancellationToken.None), Is.Empty,
            "an abandoned claim still counts against maxAttempts");
    }

    [Test]
    public async Task Abandoned_cleanup_claims_consume_the_attempt_budget()
    {
        await InsertCleanupAsync();
        var worker = CleanupWorker(new FakeStorage());
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            var claimed = (await worker.ClaimBatchAsync($"worker-{attempt}", CancellationToken.None)).Single();
            await ExpireLeaseAsync("AttachmentCleanupOutbox", claimed.Id);
            await worker.RecoverStaleLeasesAsync(CancellationToken.None);
        }

        Assert.That(await worker.ClaimBatchAsync("worker-final", CancellationToken.None), Is.Empty,
            "repeated abandoned claims must reach the attempt ceiling");
    }

    private static async Task ExpireLeaseAsync(string table, long id)
    {
        // Table names come from constants in this fixture, never from input.
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"UPDATE \"{table}\" SET \"lockedAt\" = now() - interval '30 minutes' WHERE id = $1", connection);
        command.Parameters.AddWithValue(id);
        await command.ExecuteNonQueryAsync();
    }

    [Test]
    public async Task Attachment_claim_deletes_on_success_and_retries_on_failure()
    {
        var storage = new FakeStorage();
        var worker = CleanupWorker(storage);

        await InsertCleanupAsync();
        var claimed = (await worker.ClaimBatchAsync("worker-a", CancellationToken.None)).Single();
        Assert.That(await worker.CompleteAsync(claimed, "worker-a", deleted: true, CancellationToken.None), Is.True);
        Assert.That(await CountAsync($"""SELECT count(*) FROM "AttachmentCleanupOutbox" WHERE id = {claimed.Id}"""), Is.Zero);

        await InsertCleanupAsync();
        var retried = (await worker.ClaimBatchAsync("worker-a", CancellationToken.None)).Single();
        Assert.That(await worker.CompleteAsync(retried, "worker-b", deleted: false, CancellationToken.None), Is.False);
        Assert.That(await worker.CompleteAsync(retried, "worker-a", deleted: false, CancellationToken.None), Is.True);
        var state = await ReadCleanupStateAsync(retried.Id);
        Assert.Multiple(() =>
        {
            Assert.That(state.Status, Is.EqualTo("retry"));
            Assert.That(state.Attempts, Is.EqualTo(1));
        });
    }

    private static async Task InsertEmailAsync(
        string status = "pending", int attemptCount = 0, int maxAttempts = 5,
        DateTime? nextAttemptAt = null, DateTime? lockedAt = null, string? lockedBy = null)
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO "EmailOutbox"
                (event, "declarationId", "recipientEmail", subject, body, "dedupeKey",
                 status, "attemptCount", "maxAttempts", "nextAttemptAt", "lockedAt", "lockedBy", "updatedAt")
            VALUES ('managerApproval', 'GHE-TEST-0001', 'worker@example.test', 'subject', 'body', $1,
                    $2, $3, $4, $5, $6, $7, now())
            """, connection);
        command.Parameters.AddWithValue($"dedupe-{Interlocked.Increment(ref _dedupeCounter)}");
        command.Parameters.AddWithValue(status);
        command.Parameters.AddWithValue(attemptCount);
        command.Parameters.AddWithValue(maxAttempts);
        command.Parameters.AddWithValue(nextAttemptAt ?? DateTime.UtcNow.AddMinutes(-1));
        command.Parameters.AddWithValue(lockedAt is null ? DBNull.Value : lockedAt.Value);
        command.Parameters.AddWithValue(lockedBy is null ? DBNull.Value : lockedBy);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertCleanupAsync()
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO "AttachmentCleanupOutbox" ("storageReference", status, "nextAttemptAt", "updatedAt")
            VALUES ($1, 'pending', now() - interval '1 minute', now())
            """, connection);
        command.Parameters.AddWithValue($"azurite:{Guid.NewGuid():N}");
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ForceEmailDueAsync(long id)
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """UPDATE "EmailOutbox" SET "nextAttemptAt" = now() - interval '1 minute' WHERE id = $1""", connection);
        command.Parameters.AddWithValue(id);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> FirstEmailIdAsync()
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""SELECT min(id) FROM "EmailOutbox" """, connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<string> ReadEmailStatusAsync(long id)
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""SELECT status FROM "EmailOutbox" WHERE id = $1""", connection);
        command.Parameters.AddWithValue(id);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<(string Status, int Attempts, string? ErrorCode)> ReadEmailRetryAsync(long id)
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """SELECT status, "attemptCount", "lastErrorCode" FROM "EmailOutbox" WHERE id = $1""", connection);
        command.Parameters.AddWithValue(id);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetString(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    private static async Task<(string Status, int Attempts)> ReadCleanupStateAsync(long id)
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """SELECT status, "attemptCount" FROM "AttachmentCleanupOutbox" WHERE id = $1""", connection);
        command.Parameters.AddWithValue(id);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetString(0), reader.GetInt32(1));
    }

    private static async Task<long> CountAsync(string sql)
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static EmailOutboxWorker EmailWorker(IEmailSender sender) =>
        new(Source(), sender, new WorkerStatusRegistry(), NullLogger<EmailOutboxWorker>.Instance);

    private static AttachmentCleanupWorker CleanupWorker(IAttachmentStorage storage) =>
        new(Source(), storage, new WorkerStatusRegistry(), NullLogger<AttachmentCleanupWorker>.Instance);

    private static NpgsqlDataSource Source()
    {
        if (_clusterIgnored)
        {
            Assert.Ignore(_ignoreReason);
        }

        return _dataSource!;
    }

    private static NpgsqlConnectionStringBuilder WithDatabase(NpgsqlConnectionStringBuilder source, string database) =>
        new()
        {
            Host = source.Host,
            Port = source.Port,
            Username = source.Username,
            Password = source.Password,
            SslMode = source.SslMode,
            Database = database,
        };

    private static string ToUrl(NpgsqlConnectionStringBuilder builder) => builder.ConnectionString;

    [OneTimeTearDown]
    public async Task DisposeDataSourceAsync()
    {
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
            _dataSource = null;
        }
    }

    private sealed class FakeEmailSender : IEmailSender
    {
        public bool Enabled => true;

        public Task<string?> SendAsync(
            string recipientEmail, string subject, string body, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(null);
    }

    private sealed class FakeStorage : IAttachmentStorage
    {
        public Task<string> UploadAsync(byte[] content, CancellationToken cancellationToken) =>
            Task.FromResult("azurite:fake");

        public Task<byte[]?> ReadAsync(string storageReference, CancellationToken cancellationToken) =>
            Task.FromResult<byte[]?>(null);

        public Task<bool> DeleteAsync(string storageReference, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }
}
