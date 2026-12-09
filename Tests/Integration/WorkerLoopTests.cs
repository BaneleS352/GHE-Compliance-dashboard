using System.Collections.Concurrent;
using Backend.Hosting;
using Backend.Integrations;
using Backend.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Tests.Integration;

/// <summary>
/// Hosted-service loop behavior on top of the claim/complete unit fixtures:
/// a disabled sender completes without polling, the loop delivers due rows and
/// stops on cancellation, an unhandled provider failure degrades the reported
/// state without killing the host, and two concurrent workers deliver every row
/// exactly once. Requires TEST_DATABASE_URL.
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed class WorkerLoopTests
{
    private const string LoopDb = "ghe_dotnet_worker_loop";

    private static string? _loopUrl;
    private static NpgsqlDataSource? _dataSource;
    private static bool _clusterIgnored;
    private static string _ignoreReason = "TEST_DATABASE_URL not configured; skipping the worker loop fixtures.";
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
                $"DROP DATABASE IF EXISTS \"{LoopDb}\" WITH (FORCE)", adminConnection))
            {
                await drop.ExecuteNonQueryAsync();
            }

            await using (var create = new NpgsqlCommand(
                $"CREATE DATABASE \"{LoopDb}\"", adminConnection))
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

        _loopUrl = ToUrl(WithDatabase(cluster, LoopDb));
        _dataSource = NpgsqlDataSource.Create(_loopUrl);
        await Backend.Database.PostgresMigrationRunner.RunAsync(
            _dataSource, NullLogger.Instance, CancellationToken.None);
    }

    private const long OrgId = 92001;
    private const long DepartmentId = 92601;
    private const long LoopUserId = 92101;

    [SetUp]
    public async Task ResetOutboxesAsync()
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            TRUNCATE "EmailOutbox", "AttachmentCleanupOutbox" RESTART IDENTITY;
            DELETE FROM "DeclarationFile";
            DELETE FROM "UploadedFile";
            DELETE FROM "Declaration";
            DELETE FROM "User" WHERE id IN (92101, 92102);
            DELETE FROM "Department" WHERE id = 92601;
            DELETE FROM "Organization" WHERE id = 92001;
            INSERT INTO "Organization" (id, name, "shortCode", "updatedAt")
            VALUES (92001, 'Loop Org', 'LP', now());
            INSERT INTO "Department" (id, "organizationId", name, "updatedAt")
            VALUES (92601, 92001, 'Marketing', now());
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position,
                                "organizationId", "departmentId", "updatedAt")
            VALUES (92102, 'Loop Manager', 'loop.manager@verify.test', 'approver', 'LP-2',
                    'Line Manager', 92001, 92601, now());
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position,
                                "organizationId", "departmentId", "managerId", "updatedAt")
            VALUES (92101, 'Loop User', 'loop@verify.test', 'teamMember', 'LP-1', 'Analyst',
                    92001, 92601, 92102, now());
            """, connection);
        await command.ExecuteNonQueryAsync();
    }

    [Test]
    public async Task Declaration_delete_enqueues_cleanup_and_the_worker_clears_it()
    {
        var declarations = new Backend.Services.DeclarationService(
            Source(),
            new Backend.Services.WorkflowService(Source()),
            new Backend.Services.NotificationService(new Backend.Services.EnvConfiguration()));
        var created = await declarations.CreateAsync(LoopUser(), DraftRequest(), CancellationToken.None);

        const string reference = "azurite:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        await using (var connection = await Source().OpenConnectionAsync())
        {
            await using (var upload = new NpgsqlCommand("""
                INSERT INTO "UploadedFile" (id, "originalName", "mimeType", size, "storageReference", "uploadedAt")
                VALUES (92501, 'evidence.txt', 'text/plain', 4, $1, now())
                """, connection))
            {
                upload.Parameters.AddWithValue(reference);
                await upload.ExecuteNonQueryAsync();
            }

            await using var link = new NpgsqlCommand("""
                INSERT INTO "DeclarationFile" ("declarationPk", "fileId")
                SELECT "declarationPk", 92501 FROM "Declaration" WHERE id = $1
                """, connection);
            link.Parameters.AddWithValue(created.Id);
            await link.ExecuteNonQueryAsync();
        }

        await declarations.DeleteAsync(LoopUser(), created.Id, CancellationToken.None);
        Assert.That(await OutboxReferencesAsync(), Is.EquivalentTo(new[] { reference }),
            "deleting a draft must durably enqueue blob cleanup");

        // The hosted worker performs the blob delete and clears the row.
        var storage = new FakeStorage();
        var worker = CleanupWorker(storage);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(
                async () => storage.Deleted.Contains(reference) &&
                    await CountAsync("""SELECT count(*) FROM "AttachmentCleanupOutbox" """) == 0,
                TimeSpan.FromSeconds(20));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        var remaining = await OutboxReferencesAsync();
        Assert.Multiple(() =>
        {
            Assert.That(storage.Deleted, Does.Contain(reference));
            Assert.That(remaining, Is.Empty);
        });
    }

    [Test]
    public async Task Exhausted_cleanup_is_retained_and_recoverable_by_an_operator()
    {
        await using (var connection = await Source().OpenConnectionAsync())
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO "AttachmentCleanupOutbox" ("storageReference", status, "attemptCount", "nextAttemptAt", "updatedAt")
            VALUES ('azurite:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb', 'pending', 4, now() - interval '1 minute', now())
            """, connection))
        {
            await insert.ExecuteNonQueryAsync();
        }

        var failing = CleanupWorker(new FakeStorage { Succeed = false });
        var claimed = await failing.ClaimBatchAsync("cleanup-worker", CancellationToken.None);
        Assert.That(await failing.CompleteAsync(claimed.Single(), "cleanup-worker", deleted: false, CancellationToken.None), Is.True);

        var state = await ReadCleanupStateAsync(claimed.Single().Id);
        Assert.Multiple(() =>
        {
            Assert.That(state.Status, Is.EqualTo("retry"));
            Assert.That(state.Attempts, Is.EqualTo(5));
        });
        Assert.That(await failing.ClaimBatchAsync("cleanup-worker", CancellationToken.None), Is.Empty,
            "exhausted cleanup must not be claimed automatically");

        // Operator recovery: reset the bounded retry state, then the worker
        // completes the idempotent delete.
        await ExecuteAsync("""UPDATE "AttachmentCleanupOutbox" SET status = 'pending', "attemptCount" = 0""");
        var recovered = CleanupWorker(new FakeStorage());
        var reclaimed = await recovered.ClaimBatchAsync("cleanup-worker", CancellationToken.None);
        Assert.That(await recovered.CompleteAsync(reclaimed.Single(), "cleanup-worker", deleted: true, CancellationToken.None), Is.True);
        Assert.That(await CountAsync("""SELECT count(*) FROM "AttachmentCleanupOutbox" """), Is.Zero);
    }

    [Test]
    public async Task Exhausted_email_is_retained_and_recoverable_by_an_operator()
    {
        var sender = new FakeEmailSender();
        await InsertEmailAsync("exhaust-me", maxAttempts: 1);
        var worker = new EmailOutboxWorker(
            Source(), sender, new WorkerStatusRegistry(), NullLogger<EmailOutboxWorker>.Instance);

        var claimed = await worker.ClaimBatchAsync("email-worker", CancellationToken.None);
        Assert.That(await worker.CompleteAsync(claimed.Single(), "email-worker", "smtp_send_failed", CancellationToken.None), Is.True);
        Assert.That(await ReadEmailStatusAsync(claimed.Single().Id), Is.EqualTo("failed"));
        Assert.That(await worker.ClaimBatchAsync("email-worker", CancellationToken.None), Is.Empty);

        await ExecuteAsync("""UPDATE "EmailOutbox" SET status = 'pending', "attemptCount" = 0, "nextAttemptAt" = now() - interval '1 minute'""");
        var reclaimed = await worker.ClaimBatchAsync("email-worker", CancellationToken.None);
        Assert.That(await worker.CompleteAsync(reclaimed.Single(), "email-worker", null, CancellationToken.None), Is.True);
        Assert.That(await ReadEmailStatusAsync(claimed.Single().Id), Is.EqualTo("sent"));
    }

    private static AttachmentCleanupWorker CleanupWorker(IAttachmentStorage storage) =>
        new(Source(), storage, new WorkerStatusRegistry(), NullLogger<AttachmentCleanupWorker>.Instance);

    private static CurrentUser LoopUser() => new()
    {
        Id = LoopUserId,
        Name = "Loop User",
        Email = "loop@verify.test",
        Role = "teamMember",
        IsActive = true,
        OrganizationId = OrgId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Department = "Marketing",
        Position = "Analyst",
    };

    private static Backend.Contracts.CreateDeclarationRequest DraftRequest() => new(
        Employee: "Loop User",
        EmployeeId: LoopUserId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        TeamMemberNumber: "LP-1",
        LineManager: "Loop Manager",
        Position: "Analyst",
        Department: "Marketing",
        Company: null,
        Team: null,
        Type: "Gift",
        Counterparty: "Loop Supplier",
        Value: 100,
        Submitted: "2026-12-01",
        Approver: null,
        ApproverId: null,
        Priority: "Low",
        Description: "Loop fixture declaration",
        Relationship: "Supplier",
        ReceivedGiven: "Received",
        From: "Supplier",
        ContactPerson: "Contact",
        BiddingProcess: "No",
        ContractNegotiation: null,
        Occasion: "Festive",
        Date: "2026-11-30",
        Instances: "1",
        PublicOfficial: "No",
        Substantiation: null,
        OrganizationId: OrgId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static async Task<List<string>> OutboxReferencesAsync()
    {
        var references = new List<string>();
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """SELECT "storageReference" FROM "AttachmentCleanupOutbox" ORDER BY id""", connection);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            references.Add(reader.GetString(0));
        }

        return references;
    }

    private static async Task ExecuteAsync(string sql)
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> CountAsync(string sql)
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<string> ReadEmailStatusAsync(long id)
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""SELECT status FROM "EmailOutbox" WHERE id = $1""", connection);
        command.Parameters.AddWithValue(id);
        return (string)(await command.ExecuteScalarAsync())!;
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

    [Test]
    public async Task Disabled_sender_completes_without_polling()
    {
        var registry = new WorkerStatusRegistry();
        var worker = new EmailOutboxWorker(
            Source(), new FakeEmailSender { Enabled = false }, registry,
            NullLogger<EmailOutboxWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        await (worker.ExecuteTask ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(10));
        await worker.StopAsync(CancellationToken.None);

        Assert.That(registry.Get("email-outbox").Snapshot().State, Is.EqualTo("disabled"));
    }

    [Test]
    public async Task Loop_delivers_due_rows_and_stops_on_cancellation()
    {
        await InsertEmailAsync("loop-row-1");
        await InsertEmailAsync("loop-row-2");
        var sender = new FakeEmailSender();
        var registry = new WorkerStatusRegistry();
        var worker = new EmailOutboxWorker(
            Source(), sender, registry, NullLogger<EmailOutboxWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => sender.Sent.Count >= 2, TimeSpan.FromSeconds(20));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        Assert.Multiple(() =>
        {
            Assert.That(sender.Sent, Is.EquivalentTo(new[] { "loop-row-1", "loop-row-2" }));
            Assert.That(registry.Get("email-outbox").Snapshot().State, Is.EqualTo("healthy"));
        });
    }

    [Test]
    public async Task Provider_failure_degrades_state_without_killing_the_host()
    {
        await InsertEmailAsync("failing-row");
        var sender = new FakeEmailSender { ThrowOnSend = true };
        var registry = new WorkerStatusRegistry();
        var logger = new Tests.Support.CapturingLogger<EmailOutboxWorker>();
        var worker = new EmailOutboxWorker(Source(), sender, registry, logger);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(
                () => registry.Get("email-outbox").Snapshot().ConsecutiveFailures > 0,
                TimeSpan.FromSeconds(20));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        var snapshot = registry.Get("email-outbox").Snapshot();
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.State, Is.EqualTo("degraded"));
            Assert.That(logger.Messages, Has.Some.Contains("Email outbox worker cycle failed"));
            Assert.That(logger.Messages, Has.None.Contains("provider unavailable"),
                "exception messages must not reach logs");
        });
    }

    [Test]
    public async Task Two_workers_deliver_every_row_exactly_once()
    {
        const int rows = 20;
        for (var i = 0; i < rows; i++)
        {
            await InsertEmailAsync($"shared-row-{i}");
        }

        var senderA = new FakeEmailSender();
        var senderB = new FakeEmailSender();
        var workerA = new EmailOutboxWorker(
            Source(), senderA, new WorkerStatusRegistry(), NullLogger<EmailOutboxWorker>.Instance);
        var workerB = new EmailOutboxWorker(
            Source(), senderB, new WorkerStatusRegistry(), NullLogger<EmailOutboxWorker>.Instance);

        await workerA.StartAsync(CancellationToken.None);
        await workerB.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(
                () => senderA.Sent.Count + senderB.Sent.Count >= rows,
                TimeSpan.FromSeconds(60));
        }
        finally
        {
            await workerA.StopAsync(CancellationToken.None);
            await workerB.StopAsync(CancellationToken.None);
        }

        var all = senderA.Sent.Concat(senderB.Sent).ToList();
        var distinct = all.Distinct().Count();
        Assert.Multiple(() =>
        {
            Assert.That(all, Has.Count.EqualTo(rows));
            Assert.That(distinct, Is.EqualTo(rows), "no row may be delivered twice");
        });
    }

    private static async Task InsertEmailAsync(string subject, int maxAttempts = 5)
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO "EmailOutbox"
                (event, "declarationId", "recipientEmail", subject, body, "dedupeKey",
                 status, "maxAttempts", "nextAttemptAt", "updatedAt")
            VALUES ('managerApproval', 'GHE-TEST-0001', 'worker@example.test', $1, 'body', $2,
                    'pending', $3, now() - interval '1 minute', now())
            """, connection);
        command.Parameters.AddWithValue(subject);
        command.Parameters.AddWithValue($"dedupe-{Interlocked.Increment(ref _dedupeCounter)}");
        command.Parameters.AddWithValue(maxAttempts);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(100);
        }

        Assert.Fail($"condition not met within {timeout.TotalSeconds:0}s");
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(100);
        }

        Assert.Fail($"condition not met within {timeout.TotalSeconds:0}s");
    }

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
        public bool Enabled { get; init; } = true;
        public bool ThrowOnSend { get; init; }
        public ConcurrentQueue<string> Sent { get; } = new();

        public Task<string?> SendAsync(
            string recipientEmail, string subject, string body, CancellationToken cancellationToken)
        {
            if (ThrowOnSend)
            {
                throw new InvalidOperationException("provider unavailable");
            }

            Sent.Enqueue(subject);
            return Task.FromResult<string?>(null);
        }
    }

    private sealed class FakeStorage : IAttachmentStorage
    {
        public bool Succeed { get; init; } = true;
        public ConcurrentQueue<string> Deleted { get; } = new();

        public Task<string> UploadAsync(byte[] content, CancellationToken cancellationToken) =>
            Task.FromResult("azurite:cccccccccccccccccccccccccccccccc");

        public Task<byte[]?> ReadAsync(string storageReference, CancellationToken cancellationToken) =>
            Task.FromResult<byte[]?>(null);

        public Task<bool> DeleteAsync(string storageReference, CancellationToken cancellationToken)
        {
            if (!Succeed)
            {
                return Task.FromResult(false);
            }

            Deleted.Enqueue(storageReference);
            return Task.FromResult(true);
        }
    }
}
