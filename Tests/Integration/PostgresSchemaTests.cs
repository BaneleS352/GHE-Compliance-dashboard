using Backend.Database;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using System.Diagnostics;

namespace Tests.Integration;

/// <summary>
/// PostgreSQL schema-ownership gate (mirrors `schema-integrity.test.ts` and
/// the Phase 2 exit evidence): the .NET migration runner deploys the full
/// frozen SQL stream to a clean database, records a complete Prisma-compatible
/// ledger, preserves the migration-only views/functions/triggers, is
/// idempotent, and fails closed on checksum drift, unresolved attempts,
/// history gaps, and unrecognized pre-existing schemas.
///
/// Bootstrap: the fixture derives disposable databases from TEST_DATABASE_URL
/// (any reachable cluster URL with CREATEDB rights; CI provides one). When
/// the credentials cannot create databases, the fixture ignores the gates
/// rather than failing the run. (Verified 2026-12-02 against local PG 18.)
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed class PostgresSchemaTests
{
    private const string FreshDb = "ghe_dotnet_migration_fresh";
    private const string UnmigratedDb = "ghe_dotnet_migration_unmigrated";
    private const string CliDb = "ghe_dotnet_migration_cli";
    // Gate revision 2: fixture-bootstrap + fault-injection semantics.

    private static string? FreshUrl;
    private static string? UnmigratedUrl;
    private static string? CliUrl;
    private static bool _clusterIgnored;
    private static string _ignoreReason = "TEST_DATABASE_URL not configured; skipping the PostgreSQL schema gate.";

    [OneTimeSetUp]
    public async Task EnsureDisposableDatabasesAsync()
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
            cluster = NormalizeClusterUrl(clusterUrl);
        }
        catch (Exception exception)
        {
            _clusterIgnored = true;
            _ignoreReason = $"TEST_DATABASE_URL is not a usable PostgreSQL URL ({exception.GetType().Name}).";
            return;
        }

        try
        {
            // Fresh + unmigrated are recreated each session so the deploy and
            // fail-closed gates always see pristine databases.
            await DropAndCreateDatabaseAsync(cluster, FreshDb);
            await DropAndCreateDatabaseAsync(cluster, UnmigratedDb);
            await CreateDatabaseIfMissingAsync(cluster, CliDb);
        }
        catch (PostgresException exception) when (exception.SqlState == "42501") // insufficient_privilege
        {
            _clusterIgnored = true;
            _ignoreReason = "TEST_DATABASE_URL credentials cannot create disposable databases (CREATEDB required).";
            return;
        }

        FreshUrl = BuildUrl(cluster, FreshDb);
        UnmigratedUrl = BuildUrl(cluster, UnmigratedDb);
        CliUrl = BuildUrl(cluster, CliDb);

        // The unmigrated database carries an application object but no
        // migration ledger: the runner must treat it as "not empty".
        await using var canary = await NpgsqlDataSource.Create(UnmigratedUrl).OpenConnectionAsync();
        await using var createCanary = new NpgsqlCommand(
            "CREATE TABLE IF NOT EXISTS \"User\" (id bigint PRIMARY KEY)", canary);
        await createCanary.ExecuteNonQueryAsync();

        await RunCliMigrationAsync(CliUrl!);
    }

    private static async Task RunCliMigrationAsync(string databaseUrl)
    {
        var backendDll = Path.Combine(AppContext.BaseDirectory, "Backend.dll");
        if (!File.Exists(backendDll))
        {
            throw new FileNotFoundException("The backend migration CLI was not copied beside the integration tests.", backendDll);
        }

        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(backendDll);
        start.ArgumentList.Add("--migrate");
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        start.Environment["DATABASE_MIGRATION_URL"] = databaseUrl;

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start the backend migration CLI.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await stdout;
        var error = await stderr;
        Assert.That(process.ExitCode, Is.Zero,
            $"Backend --migrate failed with exit {process.ExitCode}. stdout={output} stderr={error}");
    }

    private static NpgsqlConnectionStringBuilder NormalizeClusterUrl(string url)
    {
        var builder = new NpgsqlConnectionStringBuilder(url);
        if (string.IsNullOrWhiteSpace(builder.Host))
        {
            throw new InvalidOperationException("TEST_DATABASE_URL has no host.");
        }

        return WithDatabase(builder, "postgres");
    }

    private static NpgsqlConnectionStringBuilder WithDatabase(NpgsqlConnectionStringBuilder source, string database)
    {
        // NpgsqlConnectionStringBuilder is a mutable class (not a record), so
        // "with" is unavailable; clone the relevant fields explicitly.
        return new NpgsqlConnectionStringBuilder
        {
            Host = source.Host,
            Port = source.Port,
            Username = source.Username,
            Password = source.Password,
            SslMode = source.SslMode,
            Database = database,
        };
    }

    private static string BuildUrl(NpgsqlConnectionStringBuilder cluster, string database) =>
        WithDatabase(cluster, database).ConnectionString;

    private static async Task DropAndCreateDatabaseAsync(
        NpgsqlConnectionStringBuilder cluster, string database)
    {
        await using var adminConnection = await NpgsqlDataSource.Create(
            WithDatabase(cluster, "postgres").ConnectionString)
            .OpenConnectionAsync();
        await using (var drop = new NpgsqlCommand(
            $"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", adminConnection))
        {
            await drop.ExecuteNonQueryAsync();
        }

        await using var create = new NpgsqlCommand(
            $"CREATE DATABASE \"{database}\"", adminConnection);
        await create.ExecuteNonQueryAsync();
    }

    private static async Task CreateDatabaseIfMissingAsync(
        NpgsqlConnectionStringBuilder cluster, string database)
    {
        await using var adminConnection = await NpgsqlDataSource.Create(
            WithDatabase(cluster, "postgres").ConnectionString)
            .OpenConnectionAsync();
        await using var exists = new NpgsqlCommand(
            "SELECT 1 FROM pg_catalog.pg_database WHERE datname = $1", adminConnection);
        exists.Parameters.AddWithValue(database);
        if (await exists.ExecuteScalarAsync() is not null)
        {
            return;
        }

        await using var create = new NpgsqlCommand(
            $"CREATE DATABASE \"{database}\"", adminConnection);
        await create.ExecuteNonQueryAsync();
    }

    [Test]
    public async Task MigrationRunner_deploys_full_schema_to_clean_database()
    {
        if (_clusterIgnored)
        {
            Assert.Ignore(_ignoreReason);
        }

        var dataSource = NpgsqlDataSource.Create(FreshUrl!);
        await using var _ = dataSource;

        await PostgresMigrationRunner.RunAsync(dataSource, NullLogger.Instance, CancellationToken.None);
        // Second run: idempotent, zero pending migrations.
        await PostgresMigrationRunner.RunAsync(dataSource, NullLogger.Instance, CancellationToken.None);

        var checks = new (string Description, string Sql)[]
        {
            ("ledger rows are complete",
                "SELECT COUNT(*) FROM public.\"_prisma_migrations\" WHERE \"finished_at\" IS NOT NULL AND \"rolled_back_at\" IS NULL"),
            ("ledger records the latest migration",
                "SELECT COUNT(*) FROM public.\"_prisma_migrations\" WHERE \"migration_name\" = (SELECT \"migration_name\" FROM public.\"_prisma_migrations\" ORDER BY \"migration_name\" DESC LIMIT 1) AND \"finished_at\" IS NOT NULL"),
            ("User table exists", "SELECT to_regclass('public.\"User\"') IS NOT NULL"),
            ("Declaration table exists", "SELECT to_regclass('public.\"Declaration\"') IS NOT NULL"),
            ("EmailOutbox table exists", "SELECT to_regclass('public.\"EmailOutbox\"') IS NOT NULL"),
            ("AttachmentCleanupOutbox table exists", "SELECT to_regclass('public.\"AttachmentCleanupOutbox\"') IS NOT NULL"),
            ("WorkflowInstanceStep table exists", "SELECT to_regclass('public.\"WorkflowInstanceStep\"') IS NOT NULL"),
            ("DeclarationAuditEvent table exists", "SELECT to_regclass('public.\"DeclarationAuditEvent\"') IS NOT NULL"),
            ("append-only audit trigger function exists",
                "SELECT COUNT(*) FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'public' AND p.proname = 'reject_declaration_audit_mutation'"),
            ("email enqueue procedure exists",
                "SELECT COUNT(*) FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'public' AND p.proname = 'enqueue_email_notification'"),
        };

        foreach (var (description, sql) in checks)
        {
            await AssertScalarTrueAsync(dataSource, sql, description);
        }

        // The seven reporting/current-step views defined across the stream.
        var views = new[]
        {
            "v_declaration_status_summary",
            "v_declarations_monthly",
            "v_declaration_type_breakdown",
            "v_workflow_current_step",
            "v_workflow_step_sla",
            "v_counterparty_concentration",
            "v_high_value_declarations",
        };
        foreach (var view in views)
        {
            await AssertScalarTrueAsync(
                dataSource,
                $"SELECT to_regclass('public.{view}') IS NOT NULL",
                $"reporting view {view} exists");
        }

        // The deployed ledger must contain exactly the frozen script set.
        var ledgerCount = await ExecuteScalarAsync(
            dataSource, "SELECT COUNT(*) FROM public.\"_prisma_migrations\" WHERE \"finished_at\" IS NOT NULL AND \"rolled_back_at\" IS NULL");
        Assert.That(ledgerCount, Is.EqualTo(ExpectedMigrationCount()), "the frozen migration stream is fully recorded");
    }

    [Test]
    public async Task CliMigrationJob_ledger_is_complete_when_deployed()
    {
        if (_clusterIgnored)
        {
            Assert.Ignore(_ignoreReason);
        }

        // Evidence for the real deployment command (`dotnet Backend.dll
        // --migrate` via DATABASE_MIGRATION_URL). This test ignores when the
        // CLI deployment has not been produced yet; it hard-fails on a
        // partial ledger.
        await using var connection = await NpgsqlDataSource.Create(CliUrl!).OpenConnectionAsync();
        await using var ledgerExists = new NpgsqlCommand(
            "SELECT to_regclass('public.\"_prisma_migrations\"') IS NOT NULL", connection);
        if (await ledgerExists.ExecuteScalarAsync() is not true)
        {
            Assert.Ignore("CLI migration deployment not produced in this environment; run `dotnet Backend.dll --migrate` first.");
        }

        await using var count = new NpgsqlCommand(
            """
            SELECT COUNT(*) FROM public."_prisma_migrations"
            WHERE "finished_at" IS NOT NULL AND "rolled_back_at" IS NULL
            """, connection);
        var ledgerRows = (long)(await count.ExecuteScalarAsync())!;
        Assert.That(ledgerRows, Is.EqualTo(ExpectedMigrationCount()), "the CLI deployment must record the complete frozen stream");

        await using var latest = new NpgsqlCommand(
            """
            SELECT COUNT(*) FROM public."_prisma_migrations"
            WHERE "migration_name" = (
                SELECT "migration_name" FROM public."_prisma_migrations"
                ORDER BY "migration_name" DESC LIMIT 1
            ) AND "finished_at" IS NOT NULL
            """, connection);
        Assert.That(await latest.ExecuteScalarAsync(), Is.EqualTo(1L));
    }

    [Test]
    public async Task MigrationRunner_fails_closed_on_unrecognized_preexisting_schema()
    {
        if (_clusterIgnored)
        {
            Assert.Ignore(_ignoreReason);
        }

        // A database with GHE application objects but no recognized migration
        // ledger is not treated as empty: the runner must fail with an
        // explicit adoption requirement (plan Â§Phase 2 ownership decision).
        var dataSource = NpgsqlDataSource.Create(UnmigratedUrl!);
        await using var _ = dataSource;

        Assert.ThrowsAsync<MigrationJobException>(async () =>
            await PostgresMigrationRunner.RunAsync(dataSource, NullLogger.Instance, CancellationToken.None));
    }

    /// <summary>Failure/retry semantics (Phase 2 exit evidence): checksum
    /// drift, an unresolved migration attempt, and a history gap must each
    /// abort the runner before touching the schema. Every mutation is fully
    /// restored so the final rerun proves normal operation again.</summary>
    [Test]
    public async Task MigrationRunner_fails_closed_on_ledger_faults_and_recovers()
    {
        if (_clusterIgnored)
        {
            Assert.Ignore(_ignoreReason);
        }

        var dataSource = NpgsqlDataSource.Create(FreshUrl!);
        await using var _ = dataSource;

        const string targetMigration = "0000_baseline";
        var captured = await ReadLedgerRowAsync(dataSource, targetMigration);

        try
        {
            // a. Checksum drift: the applied file differs from the recorded
            //    checksum â†’ refuse to run.
            await ExecuteAsync(
                dataSource,
                "UPDATE public.\"_prisma_migrations\" SET checksum = 'deadbeef' WHERE \"migration_name\" = $1",
                targetMigration);
            Assert.ThrowsAsync<MigrationJobException>(async () =>
                await PostgresMigrationRunner.RunAsync(dataSource, NullLogger.Instance, CancellationToken.None));

            // b. Unresolved attempt: an unfinished ledger row requires
            //    operator review â†’ refuse to run.
            await RestoreLedgerRowAsync(dataSource, captured);
            await ExecuteAsync(
                dataSource,
                "UPDATE public.\"_prisma_migrations\" SET \"finished_at\" = NULL WHERE \"migration_name\" = $1",
                targetMigration);
            Assert.ThrowsAsync<MigrationJobException>(async () =>
                await PostgresMigrationRunner.RunAsync(dataSource, NullLogger.Instance, CancellationToken.None));

            // c. History gap: a missing applied migration before a later
            //    applied one must abort rather than re-apply out of order.
            await RestoreLedgerRowAsync(dataSource, captured);
            await ExecuteAsync(
                dataSource,
                "DELETE FROM public.\"_prisma_migrations\" WHERE \"migration_name\" = $1",
                targetMigration);
            Assert.ThrowsAsync<MigrationJobException>(async () =>
                await PostgresMigrationRunner.RunAsync(dataSource, NullLogger.Instance, CancellationToken.None));

            // d. Recovery: with the ledger restored, the runner is a no-op.
            await RestoreLedgerRowAsync(dataSource, captured);
            await PostgresMigrationRunner.RunAsync(dataSource, NullLogger.Instance, CancellationToken.None);
            var ledgerRows = await ExecuteScalarAsync(
                dataSource,
                "SELECT COUNT(*) FROM public.\"_prisma_migrations\" WHERE \"finished_at\" IS NOT NULL AND \"rolled_back_at\" IS NULL");
            Assert.That(ledgerRows, Is.EqualTo(ExpectedMigrationCount()));
        }
        finally
        {
            await RestoreLedgerRowAsync(dataSource, captured);
        }
    }

    private sealed record LedgerRow(
        string Id, string Checksum, string Name,
        DateTime StartedAt, DateTime? FinishedAt, int AppliedStepsCount);

    private static async Task<LedgerRow> ReadLedgerRowAsync(
        NpgsqlDataSource dataSource, string migrationName)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT "id", "checksum", "migration_name", "started_at",
                   "finished_at", "applied_steps_count"
            FROM public."_prisma_migrations"
            WHERE "migration_name" = $1
            """, connection);
        command.Parameters.AddWithValue(migrationName);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.That(await reader.ReadAsync(), Is.True, $"ledger row {migrationName} must exist");
        return new LedgerRow(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetDateTime(3),
            reader.IsDBNull(4) ? null : reader.GetDateTime(4),
            reader.GetInt32(5));
    }

    private static async Task RestoreLedgerRowAsync(NpgsqlDataSource dataSource, LedgerRow row)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var delete = new NpgsqlCommand(
            "DELETE FROM public.\"_prisma_migrations\" WHERE \"migration_name\" = $1", connection);
        delete.Parameters.AddWithValue(row.Name);
        await delete.ExecuteNonQueryAsync();

        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO public."_prisma_migrations"
                ("id", "checksum", "migration_name", "started_at", "finished_at", "applied_steps_count")
            VALUES ($1, $2, $3, $4, $5, $6)
            """, connection);
        insert.Parameters.AddWithValue(row.Id);
        insert.Parameters.AddWithValue(row.Checksum);
        insert.Parameters.AddWithValue(row.Name);
        insert.Parameters.AddWithValue(row.StartedAt);
        insert.Parameters.AddWithValue(row.FinishedAt ?? (object)DBNull.Value);
        insert.Parameters.AddWithValue(row.AppliedStepsCount);
        await insert.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteAsync(
        NpgsqlDataSource dataSource, string sql, string parameter)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(parameter);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task AssertScalarTrueAsync(
        NpgsqlDataSource dataSource, string sql, string description)
    {
        var result = await ExecuteScalarAsync(dataSource, sql);
        var isTrue = result is bool boolean
            ? boolean
            : result is not null && Convert.ToInt64(result, System.Globalization.CultureInfo.InvariantCulture) > 0;
        Assert.That(isTrue, Is.True, description);
    }

    private static async Task<object?> ExecuteScalarAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    /// <summary>Number of embedded migration scripts, so adding a migration
    /// does not require editing every ledger assertion.</summary>
    private static long ExpectedMigrationCount() =>
        typeof(PostgresMigrationRunner).Assembly
            .GetManifestResourceNames()
            .Count(name =>
                name.StartsWith("Backend.Database.Migrations.", StringComparison.Ordinal) &&
                name.EndsWith(".sql", StringComparison.Ordinal));

    [Test]
    public async Task Organization_integrity_constraints_reject_invalid_direct_writes()
    {
        if (_clusterIgnored)
        {
            Assert.Ignore(_ignoreReason);
        }

        var dataSource = NpgsqlDataSource.Create(FreshUrl!);
        await using var _ = dataSource;
        await PostgresMigrationRunner.RunAsync(dataSource, NullLogger.Instance, CancellationToken.None);

        await using var connection = await dataSource.OpenConnectionAsync();
        await using (var fixture = new NpgsqlCommand("""
            INSERT INTO "Organization" (id, name, "shortCode", "updatedAt")
            VALUES (99001, 'Integrity Org A', 'IOA', now()), (99002, 'Integrity Org B', 'IOB', now())
            ON CONFLICT (id) DO NOTHING;
            INSERT INTO "Department" (id, "organizationId", name, "updatedAt")
            VALUES (99101, 99001, 'Integrity Dept A', now()), (99102, 99002, 'Integrity Dept B', now())
            ON CONFLICT (id) DO NOTHING;
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position, "organizationId", "departmentId", "updatedAt")
            VALUES (99201, 'Integrity A', 'integrity.a@verify.test', 'teamMember', 'IA-1', 'Analyst', 99001, 99101, now()),
                   (99202, 'Integrity B', 'integrity.b@verify.test', 'teamMember', 'IB-2', 'Analyst', 99002, 99102, now()),
                   (99203, 'Integrity Global', 'integrity.g@verify.test', 'approver', 'IG-3', 'HR', NULL, NULL, now())
            ON CONFLICT (id) DO NOTHING;
            """, connection))
        {
            await fixture.ExecuteNonQueryAsync();
        }

        // The self-referencing FK validates existence at statement end, so a
        // manager inserted later in this same multi-row statement is valid.
        await using (var managerInsertedLater = new NpgsqlCommand("""
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position, "organizationId", "departmentId", "managerId", "updatedAt")
            VALUES (99206, 'Integrity Managed User', 'integrity.managed@verify.test', 'teamMember', 'IM-6', 'Analyst', 99001, 99101, 99207, now()),
                   (99207, 'Integrity Later Manager', 'integrity.manager@verify.test', 'approver', 'IM-7', 'Manager', 99001, 99101, NULL, now())
            """, connection))
        {
            Assert.That(await managerInsertedLater.ExecuteNonQueryAsync(), Is.EqualTo(2));
        }

        await using (var managerLink = new NpgsqlCommand(
            """SELECT "managerId" FROM "User" WHERE id = 99206""", connection))
        {
            Assert.That(await managerLink.ExecuteScalarAsync(), Is.EqualTo(99207L));
        }

        // Department must belong to the user's organization.
        var wrongDepartment = Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position, "organizationId", "departmentId", "updatedAt")
                VALUES (99204, 'Integrity Wrong Dept', 'integrity.wd@verify.test', 'teamMember', 'IWD-4', 'Analyst', 99001, 99102, now())
                """, connection);
            await command.ExecuteNonQueryAsync();
        });
        Assert.That(wrongDepartment!.ConstraintName, Is.EqualTo("User_departmentId_organizationId_fkey"));

        // A global user cannot link an organization-scoped department.
        var globalDepartment = Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position, "organizationId", "departmentId", "updatedAt")
                VALUES (99205, 'Integrity Global Dept', 'integrity.gd@verify.test', 'teamMember', 'IGD-5', 'Analyst', NULL, 99101, now())
                """, connection);
            await command.ExecuteNonQueryAsync();
        });
        Assert.That(globalDepartment!.ConstraintName, Is.EqualTo("User_global_department_check"));

        // Manager organization must match when both are scoped.
        var crossOrganizationManager = Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var command = new NpgsqlCommand(
                """UPDATE "User" SET "managerId" = 99202 WHERE id = 99201""", connection);
            await command.ExecuteNonQueryAsync();
        });
        Assert.That(crossOrganizationManager!.ConstraintName, Is.EqualTo("User_manager_organization_check"));

        // A global manager remains allowed for a scoped user.
        await using (var allowed = new NpgsqlCommand(
            """UPDATE "User" SET "managerId" = 99203 WHERE id = 99201""", connection))
        {
            Assert.That(await allowed.ExecuteNonQueryAsync(), Is.EqualTo(1));
        }
    }
}
