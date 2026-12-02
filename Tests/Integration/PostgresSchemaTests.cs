using Backend.Database;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Tests.Integration;

/// <summary>
/// PostgreSQL schema-ownership gate (mirrors `schema-integrity.test.ts`):
/// the .NET migration runner deploys the full frozen SQL stream to a clean
/// database, records a complete Prisma-compatible ledger, preserves the
/// migration-only views/functions/triggers, and is idempotent. Requires a
/// disposable clean database via TEST_DATABASE_URL (CI provides it).
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed class PostgresSchemaTests
{
    [Test]
    public async Task MigrationRunner_deploys_full_schema_to_clean_database()
    {
        var connectionString = Environment.GetEnvironmentVariable("TEST_DATABASE_URL");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            Assert.Ignore("TEST_DATABASE_URL not configured; skipping the PostgreSQL schema gate.");
        }

        var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var _ = dataSource;

        await PostgresMigrationRunner.RunAsync(dataSource, NullLogger.Instance, CancellationToken.None);
        // Second run: idempotent, zero pending migrations.
        await PostgresMigrationRunner.RunAsync(dataSource, NullLogger.Instance, CancellationToken.None);

        var checks = new (string Description, string Sql)[]
        {
            ("ledger rows are complete",
                "SELECT COUNT(*) FROM public.\"_prisma_migrations\" WHERE \"finished_at\" IS NOT NULL AND \"rolled_back_at\" IS NULL"),
            ("ledger records the latest migration",
                "SELECT COUNT(*) FROM public.\"_prisma_migrations\" WHERE \"migration_name\" = '0026_remove_local_phone_auth' AND \"finished_at\" IS NOT NULL"),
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
        Assert.That(ledgerCount, Is.EqualTo(30), "the frozen migration stream contains 30 scripts");
    }

    [Test]
    public async Task MigrationRunner_fails_closed_on_unrecognized_preexisting_schema()
    {
        // A database with GHE application objects but no recognized migration
        // ledger is not treated as empty: the runner must fail with an
        // explicit adoption requirement (plan §Phase 2 ownership decision).
        var connectionString = Environment.GetEnvironmentVariable("TEST_DATABASE_URL_UNMIGRATED");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            Assert.Ignore("TEST_DATABASE_URL_UNMIGRATED not configured; skipping the fail-closed adoption gate.");
        }

        var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var _ = dataSource;

        Assert.ThrowsAsync<MigrationJobException>(async () =>
            await PostgresMigrationRunner.RunAsync(dataSource, NullLogger.Instance, CancellationToken.None));
    }

    private static async Task AssertScalarTrueAsync(
        NpgsqlDataSource dataSource, string sql, string description)
    {
        var result = await ExecuteScalarAsync(dataSource, sql);
        Assert.That(result, Is.True, description);
    }

    private static async Task<object?> ExecuteScalarAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }
}
