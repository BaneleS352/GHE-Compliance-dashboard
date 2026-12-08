using System.Diagnostics;
using Backend.Security;
using Backend.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Tests.Integration;

/// <summary>
/// Recorded ASP.NET latency baseline for the core read paths against a
/// disposable PostgreSQL database with 200 declarations. There is no Node
/// baseline any more (owner-accepted retirement exception), so this asserts
/// only generous service-objective floors that catch order-of-magnitude
/// regressions, and prints p50/p95 for release records. Requires
/// TEST_DATABASE_URL.
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed class LatencyBaselineTests
{
    private const string LatencyDb = "ghe_dotnet_latency";
    private const long OrgId = 96001;
    private const long DepartmentId = 96101;
    private const long DeclarerId = 96201;
    private const long ManagerId = 96202;
    private const long CounterpartyId = 96301;
    private const int Declarations = 200;
    private const double P95BudgetMilliseconds = 1500;

    private static string? _latencyUrl;
    private static NpgsqlDataSource? _dataSource;
    private static bool _clusterIgnored;
    private static string _ignoreReason = "TEST_DATABASE_URL not configured; skipping the latency baseline.";

    [OneTimeSetUp]
    public async Task DeploySchemaAndDataAsync()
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
                $"DROP DATABASE IF EXISTS \"{LatencyDb}\" WITH (FORCE)", adminConnection))
            {
                await drop.ExecuteNonQueryAsync();
            }

            await using (var create = new NpgsqlCommand(
                $"CREATE DATABASE \"{LatencyDb}\"", adminConnection))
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

        _latencyUrl = ToUrl(WithDatabase(cluster, LatencyDb));
        _dataSource = NpgsqlDataSource.Create(_latencyUrl);
        await Backend.Database.PostgresMigrationRunner.RunAsync(
            _dataSource, NullLogger.Instance, CancellationToken.None);

        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var seed = new NpgsqlCommand($"""
            INSERT INTO "Organization" (id, name, "shortCode", "updatedAt")
            VALUES ({OrgId}, 'Latency Org', 'LO', now());
            INSERT INTO "Department" (id, "organizationId", name, "updatedAt")
            VALUES ({DepartmentId}, {OrgId}, 'Marketing', now());
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position,
                                "organizationId", "departmentId", "updatedAt")
            VALUES ({DeclarerId}, 'Latency User', 'latency@verify.test', 'teamMember', 'LAT-1',
                    'Analyst', {OrgId}, {DepartmentId}, now()),
                   ({ManagerId}, 'Latency Manager', 'latency.m@verify.test', 'approver', 'LAT-2',
                    'Line Manager', {OrgId}, {DepartmentId}, now());
            INSERT INTO "Counterparty" (id, name, "organizationId", "updatedAt")
            VALUES ({CounterpartyId}, 'Latency Supplier', {OrgId}, now());
            INSERT INTO "SystemConfig" (id, "highValueThreshold", "mediumValueThreshold",
                "slaEscalationDays", "maxDeclarationsPerCounterparty", "maximumValue",
                "emailTemplate")
            VALUES ('default', 1000, 1000, 3, 5, 1000000, 'Latency template');

            INSERT INTO "Declaration"
                (id, type, value, status, priority, "organizationId", "eventDate", "submittedAt",
                 "declarerUserId", "currentApproverUserId", "counterpartyId", "updatedAt")
            SELECT 'GHE-2026-' || lpad(n::text, 6, '0'), 'Gift', 100 + n * 10, 'Pending', 'Low',
                   {OrgId}, now() - interval '1 day', now() - (n || ' minutes')::interval,
                   {DeclarerId}, {ManagerId}, {CounterpartyId}, now()
            FROM generate_series(1, {Declarations}) AS n;

            INSERT INTO "DeclarationSnapshot"
                ("declarationPk", "declarerName", "employeeNumber", "positionTitle", department, "managerDisplayName")
            SELECT "declarationPk", 'Latency User', 'LAT-1', 'Analyst', 'Marketing', 'Latency Manager'
            FROM "Declaration" WHERE "organizationId" = {OrgId};

            INSERT INTO "DeclarationDetail"
                ("declarationPk", description, occasion, relationship, "receivedGiven", "fromField",
                 "contactPerson", "biddingProcess", instances, "publicOfficial")
            SELECT "declarationPk", 'Latency declaration', 'Business Meeting', 'Supplier', 'Received',
                   'Supplier', 'Contact', 'No', '1', 'No'
            FROM "Declaration" WHERE "organizationId" = {OrgId};
            """, connection);
        await seed.ExecuteNonQueryAsync();
    }

    [Test]
    public async Task Core_read_paths_stay_within_the_recorded_budget()
    {
        var declarations = new DeclarationService(
            Source(), new WorkflowService(Source()), new NotificationService(new EnvConfiguration()));
        var workflow = new WorkflowService(Source());
        var reports = new ReportService(Source());
        var declarer = User(DeclarerId, "teamMember", "Analyst");
        var approver = User(ManagerId, "approver", "Line Manager");

        var list = await MeasureAsync(() => declarations.ListAsync(
            declarer, null, null, 100, 0, CancellationToken.None));
        var detail = await MeasureAsync(() => declarations.GetDetailAsync(
            declarer, "GHE-2026-000100", CancellationToken.None));
        var queue = await MeasureAsync(() => workflow.FetchActionableQueueAsync(
            approver, 100, 0, CancellationToken.None));
        var reportList = await MeasureAsync(() => reports.GetListAsync(
            approver, null, null, null, null, null, 100, 0, CancellationToken.None));
        var highValue = await MeasureAsync(() => reports.GetHighValueAsync(
            approver, null, null, null, null, CancellationToken.None));

        TestContext.Progress.WriteLine(
            $"latency p50/p95 ms: list={list.P50:0.0}/{list.P95:0.0} detail={detail.P50:0.0}/{detail.P95:0.0} " +
            $"queue={queue.P50:0.0}/{queue.P95:0.0} report-list={reportList.P50:0.0}/{reportList.P95:0.0} " +
            $"high-value={highValue.P50:0.0}/{highValue.P95:0.0}");

        Assert.Multiple(() =>
        {
            Assert.That(list.P95, Is.LessThan(P95BudgetMilliseconds), "declaration list p95");
            Assert.That(detail.P95, Is.LessThan(P95BudgetMilliseconds), "declaration detail p95");
            Assert.That(queue.P95, Is.LessThan(P95BudgetMilliseconds), "approval queue p95");
            Assert.That(reportList.P95, Is.LessThan(P95BudgetMilliseconds), "report list p95");
            Assert.That(highValue.P95, Is.LessThan(P95BudgetMilliseconds), "high-value report p95");
        });
    }

    private static async Task<(double P50, double P95)> MeasureAsync(Func<Task> action, int iterations = 20)
    {
        await action(); // warm-up
        var timings = new List<double>(iterations);
        for (var i = 0; i < iterations; i++)
        {
            var stopwatch = Stopwatch.StartNew();
            await action();
            stopwatch.Stop();
            timings.Add(stopwatch.Elapsed.TotalMilliseconds);
        }

        timings.Sort();
        return (timings[timings.Count / 2], timings[(int)Math.Ceiling(timings.Count * 0.95) - 1]);
    }

    private static CurrentUser User(long id, string role, string position) => new()
    {
        Id = id,
        Name = $"User {id}",
        Email = $"user{id}@verify.test",
        Role = role,
        IsActive = true,
        IsAdmin = role == "admin",
        OrganizationId = OrgId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Department = "Marketing",
        Position = position,
    };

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
}
