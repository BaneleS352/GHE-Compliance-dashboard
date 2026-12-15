using GheFixtures;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Tests.Integration;

/// <summary>
/// Seed fixture invariants (browser/test dataset). Runs the real .NET seed
/// against a disposable PostgreSQL database and asserts the dataset the
/// Playwright suite depends on, its idempotency, identity links, local
/// credentials, workflow rows, and sequence reset. Requires TEST_DATABASE_URL.
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed class SeedFixtureTests
{
    private const string SeedDb = "ghe_dotnet_seed_fixture";
    private const string TestIssuer = "http://127.0.0.1:55439";

    private static string? _seedUrl;
    private static string _seedDatabaseName = SeedDb;
    private static NpgsqlConnectionStringBuilder? _clusterConnection;
    private static NpgsqlDataSource? _dataSource;
    private static bool _cleanupSeedDatabase;
    private static bool _clusterIgnored;
    private static string _ignoreReason = "TEST_DATABASE_URL not configured; skipping the seed fixture.";

    private static readonly SeedCommand.SeedOptions Options = new(
        LocalAuthEnabled: true, TestIdentitySeed: true, OidcIssuer: TestIssuer, NodeEnv: "test");

    [OneTimeSetUp]
    public async Task DeploySchemaAsync()
    {
        var suffix = Environment.GetEnvironmentVariable("TEST_DATABASE_SUFFIX")?.Trim();
        if (!string.IsNullOrWhiteSpace(suffix) &&
            !System.Text.RegularExpressions.Regex.IsMatch(suffix, "^[A-Za-z0-9_]{1,32}$"))
        {
            throw new InvalidOperationException("TEST_DATABASE_SUFFIX must contain only letters, numbers, and underscores.");
        }

        _cleanupSeedDatabase = !string.IsNullOrWhiteSpace(suffix);
        _seedDatabaseName = _cleanupSeedDatabase ? $"{SeedDb}_{suffix}" : SeedDb;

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
            _clusterConnection = cluster;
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
                $"DROP DATABASE IF EXISTS \"{_seedDatabaseName}\" WITH (FORCE)", adminConnection))
            {
                await drop.ExecuteNonQueryAsync();
            }

            await using (var create = new NpgsqlCommand(
                $"CREATE DATABASE \"{_seedDatabaseName}\"", adminConnection))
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

        _seedUrl = ToUrl(WithDatabase(cluster, _seedDatabaseName));
        _dataSource = NpgsqlDataSource.Create(_seedUrl);
        await Backend.Database.PostgresMigrationRunner.RunAsync(
            _dataSource, NullLogger.Instance, CancellationToken.None);
    }

    [Test]
    public async Task Seed_writes_the_complete_fixture_dataset()
    {
        await RunSeedAsync();

        var expectedSteps = SeedData.WorkflowInstances.Sum(instance => instance.Steps.Count);
        var counts = new
        {
            Organizations = await CountAsync("""SELECT count(*) FROM "Organization" """),
            Users = await CountAsync("""SELECT count(*) FROM "User" """),
            Departments = await CountAsync("""SELECT count(*) FROM "Department" """),
            Counterparties = await CountAsync("""SELECT count(*) FROM "Counterparty" """),
            Declarations = await CountAsync("""SELECT count(*) FROM "Declaration" """),
            Snapshots = await CountAsync("""SELECT count(*) FROM "DeclarationSnapshot" """),
            Details = await CountAsync("""SELECT count(*) FROM "DeclarationDetail" """),
            Rules = await CountAsync("""SELECT count(*) FROM "WorkflowRule" """),
            RuleSteps = await CountAsync("""SELECT count(*) FROM "WorkflowRuleStep" """),
            Instances = await CountAsync("""SELECT count(*) FROM "WorkflowInstance" """),
            Steps = await CountAsync("""SELECT count(*) FROM "WorkflowInstanceStep" """),
            Options = await CountAsync("""SELECT count(*) FROM "ApprovalOption" """),
            Config = await CountAsync("""SELECT count(*) FROM "SystemConfig" WHERE id = 'default' """),
        };
        Assert.Multiple(() =>
        {
            Assert.That(counts.Organizations, Is.EqualTo(3));
            Assert.That(counts.Users, Is.EqualTo(21));
            Assert.That(counts.Departments, Is.GreaterThan(0));
            Assert.That(counts.Counterparties, Is.EqualTo(20));
            Assert.That(counts.Declarations, Is.EqualTo(20));
            Assert.That(counts.Snapshots, Is.EqualTo(20));
            Assert.That(counts.Details, Is.EqualTo(20));
            Assert.That(counts.Rules, Is.EqualTo(2));
            Assert.That(counts.RuleSteps, Is.EqualTo(3));
            Assert.That(counts.Instances, Is.EqualTo(18));
            Assert.That(counts.Steps, Is.EqualTo(expectedSteps));
            Assert.That(counts.Options, Is.EqualTo(5));
            Assert.That(counts.Config, Is.EqualTo(1));
        });

        // Spot checks on browser-visible data.
        var nikeRow = await ScalarAsync("""
            SELECT count(*) FROM "Declaration" d
            JOIN "Counterparty" cp ON cp.id = d."counterpartyId"
            JOIN "DeclarationSnapshot" s ON s."declarationPk" = d."declarationPk"
            WHERE d.id = 'GHE-2025-0011' AND cp.name = 'Nike SA' AND d.value = 1500
              AND d.status = 'Pending' AND s.department = 'Marketing'
            """);
        var returnedStep = await ScalarAsync("""
            SELECT count(*) FROM "WorkflowInstanceStep" st
            JOIN "Declaration" d ON d."declarationPk" = st."declarationPk"
            WHERE d.id = 'GHE-2024-0041' AND st.role = 'hr' AND st.status = 'returned'
            """);
        Assert.Multiple(() =>
        {
            Assert.That(nikeRow, Is.EqualTo(1));
            Assert.That(returnedStep, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Seed_links_test_identities_and_local_credentials()
    {
        await RunSeedAsync();
        var linked = await CountAsync("""
            SELECT count(*) FROM "User"
            WHERE "providerSubject" LIKE 'test-oid-e2e-%' AND "providerIssuer" = 'http://127.0.0.1:55439'
            """);
        var codeBasedAdminLinked = await CountAsync("""
            SELECT count(*) FROM "User"
            WHERE email = 'sipho.n@npn.co.za'
              AND "providerSubject" = 'test-oid-e2e-sipho.n@npn.co.za'
              AND "providerIssuer" = 'http://127.0.0.1:55439'
            """);
        var audits = await CountAsync("""SELECT count(*) FROM "IdentityLinkAudit" """);
        var localCredentials = await CountAsync("""
            SELECT count(*) FROM "User"
            WHERE "localAuthEnabled" AND "passwordEnrollmentRequired" AND "passwordHash" IS NOT NULL
            """);
        Assert.Multiple(() =>
        {
            Assert.That(linked, Is.EqualTo(5));
            Assert.That(codeBasedAdminLinked, Is.EqualTo(1));
            Assert.That(audits, Is.EqualTo(5));
            Assert.That(localCredentials, Is.EqualTo(4));
        });
    }

    [Test]
    public async Task Seed_is_idempotent_and_resets_identity_sequences()
    {
        await RunSeedAsync();
        await RunSeedAsync();

        var users = await CountAsync("""SELECT count(*) FROM "User" """);
        var declarations = await CountAsync("""SELECT count(*) FROM "Declaration" """);
        var steps = await CountAsync("""SELECT count(*) FROM "WorkflowInstanceStep" """);
        Assert.Multiple(() =>
        {
            Assert.That(users, Is.EqualTo(21));
            Assert.That(declarations, Is.EqualTo(20));
            Assert.That(steps, Is.EqualTo(SeedData.WorkflowInstances.Sum(instance => instance.Steps.Count)));
        });

        // The sequence must continue after the explicit fixture ids.
        await using var connection = await Source().OpenConnectionAsync();
        await using var insert = new NpgsqlCommand("""
            INSERT INTO "User" (name, email, role, "teamMemberNumber", position, "updatedAt")
            VALUES ('Sequence Probe', 'sequence.probe@verify.test', 'teamMember', 'SP-1', 'Analyst', now())
            RETURNING id
            """, connection);
        var newId = (long)(await insert.ExecuteScalarAsync())!;
        Assert.That(newId, Is.GreaterThan(21));
        await using var cleanup = new NpgsqlCommand("""DELETE FROM "User" WHERE id = $1""", connection);
        cleanup.Parameters.AddWithValue(newId);
        await cleanup.ExecuteNonQueryAsync();
    }

    private static async Task RunSeedAsync()
    {
        await using var connection = await Source().OpenConnectionAsync();
        await SeedCommand.SeedAsync(connection, Options);
    }

    private static async Task<long> CountAsync(string sql) =>
        Convert.ToInt64(await ScalarAsync(sql), System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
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

        if (!_cleanupSeedDatabase || _clusterConnection is null)
        {
            return;
        }

        await using var adminDataSource = NpgsqlDataSource.Create(ToUrl(WithDatabase(_clusterConnection, "postgres")));
        await using var adminConnection = await adminDataSource.OpenConnectionAsync();
        await using var drop = new NpgsqlCommand(
            $"DROP DATABASE IF EXISTS \"{_seedDatabaseName}\" WITH (FORCE)", adminConnection);
        await drop.ExecuteNonQueryAsync();
    }
}
