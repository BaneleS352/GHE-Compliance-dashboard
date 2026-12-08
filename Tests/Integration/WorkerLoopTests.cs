using System.Collections.Concurrent;
using Backend.Hosting;
using Backend.Integrations;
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

    [SetUp]
    public async Task ResetOutboxesAsync()
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """TRUNCATE "EmailOutbox", "AttachmentCleanupOutbox" RESTART IDENTITY""", connection);
        await command.ExecuteNonQueryAsync();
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
        var worker = new EmailOutboxWorker(
            Source(), sender, registry, NullLogger<EmailOutboxWorker>.Instance);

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

        Assert.That(registry.Get("email-outbox").Snapshot().State, Is.EqualTo("degraded"));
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

    private static async Task InsertEmailAsync(string subject)
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO "EmailOutbox"
                (event, "declarationId", "recipientEmail", subject, body, "dedupeKey",
                 status, "nextAttemptAt", "updatedAt")
            VALUES ('managerApproval', 'GHE-TEST-0001', 'worker@example.test', $1, 'body', $2,
                    'pending', now() - interval '1 minute', now())
            """, connection);
        command.Parameters.AddWithValue(subject);
        command.Parameters.AddWithValue($"dedupe-{Interlocked.Increment(ref _dedupeCounter)}");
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
}
