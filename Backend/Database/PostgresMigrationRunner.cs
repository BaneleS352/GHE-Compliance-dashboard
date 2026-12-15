using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Backend.Database;

internal static class PostgresMigrationRunner
{
    private const long AdvisoryLockKey = 7_153_884_021_268_411;
    private const int MigrationCommandTimeoutSeconds = 900;
    private const string LedgerTable = "public.\"_prisma_migrations\"";
    private const string MigrationResourcePrefix = "Backend.Database.Migrations.";

    public static async Task RunAsync(
        NpgsqlDataSource dataSource,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var migrations = ReadMigrations();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await AcquireLockAsync(connection, cancellationToken);

        try
        {
            var ledgerExists = await HasMigrationLedgerAsync(connection, cancellationToken);
            if (!ledgerExists && await HasApplicationObjectsAsync(connection, cancellationToken))
            {
                throw new MigrationJobException(
                    "Database has application objects but no recognized migration history; explicit adoption is required.");
            }

            await EnsureLedgerAsync(connection, cancellationToken);
            var history = await ReadHistoryAsync(connection, cancellationToken);
            var applied = ValidateHistory(migrations, history);
            var pending = FindPendingMigrations(migrations, applied);

            if (pending.Count == 0)
            {
                logger.LogInformation("PostgreSQL schema is current at migration {MigrationName}.",
                    applied.Count == 0 ? "empty" : migrations[^1].Name);
                return;
            }

            if (applied.Count == 0 && await HasApplicationObjectsAsync(connection, cancellationToken))
            {
                throw new MigrationJobException(
                    "Database has application objects but no recognized migration history; explicit adoption is required.");
            }

            foreach (var migration in pending)
            {
                await ApplyMigrationAsync(connection, migration, logger, cancellationToken);
            }
        }
        finally
        {
            await ReleaseLockAsync(connection, logger, cancellationToken);
        }
    }

    private static List<SqlMigration> ReadMigrations()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var names = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(MigrationResourcePrefix, StringComparison.Ordinal) &&
                name.EndsWith(".sql", StringComparison.Ordinal))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        if (names.Length == 0)
        {
            throw new MigrationJobException("No embedded PostgreSQL migrations were found.");
        }

        var migrations = new List<SqlMigration>(names.Length);
        foreach (var resourceName in names)
        {
            using var stream = assembly.GetManifestResourceStream(resourceName)
                ?? throw new MigrationJobException("A PostgreSQL migration resource could not be opened.");
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var bytes = buffer.ToArray();
            var name = resourceName[MigrationResourcePrefix.Length..(resourceName.Length - ".sql".Length)];
            var sql = NormalizeSqlLineEndings(new UTF8Encoding(false, true).GetString(bytes));
            var canonicalBytes = new UTF8Encoding(false).GetBytes(sql);
            var checksum = ComputeChecksum(canonicalBytes);
            var legacyChecksums = GetLegacyChecksums(sql, bytes);
            migrations.Add(new SqlMigration(name, checksum, legacyChecksums, sql));
        }

        return migrations;
    }

    private static async Task AcquireLockAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock($1)", connection);
        command.Parameters.AddWithValue(AdvisoryLockKey);
        var acquired = await command.ExecuteScalarAsync(cancellationToken);
        if (acquired is not true)
        {
            throw new MigrationJobException("Another ASP.NET schema migration job is already running.");
        }
    }

    private static async Task ReleaseLockAsync(
        NpgsqlConnection connection,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock($1)", connection);
            command.Parameters.AddWithValue(AdvisoryLockKey);
            await command.ExecuteScalarAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            // Pooled connections can outlive this scope; retire the pool so a
            // session-level advisory lock cannot leak into a later job.
            NpgsqlConnection.ClearPool(connection);
            logger.LogWarning("Could not explicitly release the migration lock ({ErrorType}); its connection pool was cleared.",
                exception.GetType().Name);
        }
    }

    private static async Task EnsureLedgerAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        // The DDL lives in Database/MigrationLedger.sql so CI and the operator
        // scripts apply the same definition instead of retyping it.
        using var stream = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("Backend.Database.MigrationLedger.sql")
            ?? throw new MigrationJobException("The migration ledger resource could not be opened.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var sql = new UTF8Encoding(false, true).GetString(buffer.ToArray());

        await using var command = new NpgsqlCommand(sql, connection)
        {
            CommandTimeout = MigrationCommandTimeoutSeconds,
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> HasMigrationLedgerAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        const string sql = "SELECT to_regclass('public.\"_prisma_migrations\"') IS NOT NULL;";
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task<List<MigrationRecord>> ReadHistoryAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        var history = new List<MigrationRecord>();
        var sql = $"""
            SELECT "migration_name", "checksum", "finished_at" IS NOT NULL, "rolled_back_at" IS NOT NULL
            FROM {LedgerTable}
            ORDER BY "started_at", "id";
            """;

        await using var command = new NpgsqlCommand(sql, connection)
        {
            CommandTimeout = MigrationCommandTimeoutSeconds,
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            history.Add(new MigrationRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetBoolean(2),
                reader.GetBoolean(3)));
        }

        return history;
    }

    private static Dictionary<string, SqlMigration> ValidateHistory(
        IReadOnlyList<SqlMigration> migrations,
        IReadOnlyList<MigrationRecord> history)
    {
        var byName = migrations.ToDictionary(migration => migration.Name, StringComparer.Ordinal);
        var applied = new Dictionary<string, SqlMigration>(StringComparer.Ordinal);

        foreach (var record in history)
        {
            if (!byName.TryGetValue(record.Name, out var migration))
            {
                throw new MigrationJobException("Database migration history contains an unknown migration.");
            }

            if (!IsChecksumMatch(record.Checksum, migration.Checksum, migration.LegacyChecksums))
            {
                throw new MigrationJobException("A migration file differs from the checksum recorded in PostgreSQL.");
            }

            if (!record.Finished && !record.RolledBack)
            {
                throw new MigrationJobException("Database contains an unresolved migration attempt; operator review is required.");
            }

            if (record.Finished && !record.RolledBack && !applied.TryAdd(record.Name, migration))
            {
                throw new MigrationJobException("Database migration history contains duplicate active applications.");
            }
        }

        return applied;
    }

    private static List<SqlMigration> FindPendingMigrations(
        IReadOnlyList<SqlMigration> migrations,
        IReadOnlyDictionary<string, SqlMigration> applied)
    {
        var pending = new List<SqlMigration>();
        var encounteredPending = false;

        foreach (var migration in migrations)
        {
            if (applied.ContainsKey(migration.Name))
            {
                if (encounteredPending)
                {
                    throw new MigrationJobException("Database migration history has a gap before an applied migration.");
                }

                continue;
            }

            encounteredPending = true;
            pending.Add(migration);
        }

        return pending;
    }

    internal static string NormalizeSqlLineEndings(string sql) =>
        sql.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    internal static string ComputeChecksum(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    internal static string[] GetLegacyChecksums(string normalizedSql, byte[] originalBytes)
    {
        var normalized = NormalizeSqlLineEndings(normalizedSql);
        var utf8 = new UTF8Encoding(false);
        return
        [
            ComputeChecksum(originalBytes),
            ComputeChecksum(utf8.GetBytes(normalized)),
            ComputeChecksum(utf8.GetBytes(normalized.Replace("\n", "\r\n", StringComparison.Ordinal))),
            ComputeChecksum(utf8.GetBytes(normalized.Replace("\n", "\r", StringComparison.Ordinal))),
        ];
    }

    internal static bool IsChecksumMatch(string recorded, string canonical, IReadOnlyCollection<string> legacyChecksums) =>
        string.Equals(recorded, canonical, StringComparison.OrdinalIgnoreCase) ||
        legacyChecksums.Any(checksum => string.Equals(recorded, checksum, StringComparison.OrdinalIgnoreCase));

    private static async Task<bool> HasApplicationObjectsAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT EXISTS (
                SELECT 1
                FROM pg_catalog.pg_class AS c
                INNER JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace
                WHERE n.nspname = 'public'
                  AND c.relkind IN ('r', 'p', 'v', 'm', 'S', 'f')
                  AND c.relname <> '_prisma_migrations'
            );
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task ApplyMigrationAsync(
        NpgsqlConnection connection,
        SqlMigration migration,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var id = Guid.NewGuid().ToString();

        try
        {
            const string startSql = $"""
                INSERT INTO {LedgerTable} ("id", "checksum", "migration_name", "applied_steps_count")
                VALUES ($1, $2, $3, 0);
                """;
            await using (var start = new NpgsqlCommand(startSql, connection, transaction))
            {
                start.Parameters.AddWithValue(id);
                start.Parameters.AddWithValue(migration.Checksum);
                start.Parameters.AddWithValue(migration.Name);
                await start.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var script = new NpgsqlCommand(migration.Sql, connection, transaction)
            {
                CommandTimeout = MigrationCommandTimeoutSeconds,
            })
            {
                await script.ExecuteNonQueryAsync(cancellationToken);
            }

            var finishSql = $"UPDATE {LedgerTable} SET \"finished_at\" = clock_timestamp() WHERE \"id\" = $1;";
            await using (var finish = new NpgsqlCommand(finishSql, connection, transaction))
            {
                finish.Parameters.AddWithValue(id);
                await finish.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            logger.LogInformation("Applied PostgreSQL migration {MigrationName}.", migration.Name);
        }
        catch (PostgresException exception)
        {
            logger.LogError("PostgreSQL migration {MigrationName} failed with SQLSTATE {SqlState}.",
                migration.Name,
                exception.SqlState);
            throw new MigrationJobException($"PostgreSQL migration '{migration.Name}' failed; review database diagnostics.");
        }
    }

    private sealed record SqlMigration(string Name, string Checksum, string[] LegacyChecksums, string Sql);
    private sealed record MigrationRecord(string Name, string Checksum, bool Finished, bool RolledBack);
}

internal sealed class MigrationJobException : Exception
{
    public MigrationJobException(string message) : base(message)
    {
    }
}
