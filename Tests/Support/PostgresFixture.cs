using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Tests.Support;

/// <summary>
/// Shared PostgreSQL fixture for integration tests: derives a disposable
/// database from TEST_DATABASE_URL (a cluster URL with CREATEDB rights),
/// deploys the frozen migration stream, and exposes small query helpers.
/// Subclasses add their own seed in a [OneTimeSetUp] (the base setup runs
/// first) and keep tests independent by resetting their own rows.
/// </summary>
public abstract class PostgresFixture
{
    private NpgsqlDataSource? _dataSource;
    private string _fixtureDatabaseName = string.Empty;
    private string? _adminConnectionString;
    private bool _fixtureDatabaseCreated;
    private bool _cleanupFixtureDatabase;
    private bool _ignored;
    private string _ignoreReason = "TEST_DATABASE_URL not configured; skipping the PostgreSQL fixture.";

    protected abstract string DatabaseName { get; }

    protected NpgsqlDataSource DataSource
    {
        get
        {
            if (_ignored)
            {
                Assert.Ignore(_ignoreReason);
            }

            return _dataSource!;
        }
    }

    [OneTimeSetUp]
    public async Task InitializePostgresFixtureAsync()
    {
        var suffix = Environment.GetEnvironmentVariable("TEST_DATABASE_SUFFIX")?.Trim();
        if (!string.IsNullOrWhiteSpace(suffix) && !System.Text.RegularExpressions.Regex.IsMatch(suffix, "^[A-Za-z0-9_]{1,32}$"))
        {
            throw new InvalidOperationException("TEST_DATABASE_SUFFIX must contain only letters, numbers, and underscores.");
        }

        _cleanupFixtureDatabase = !string.IsNullOrWhiteSpace(suffix);
        _fixtureDatabaseName = _cleanupFixtureDatabase ? $"{DatabaseName}_{suffix}" : DatabaseName;

        var clusterUrl = Environment.GetEnvironmentVariable("TEST_DATABASE_URL");
        if (string.IsNullOrWhiteSpace(clusterUrl))
        {
            _ignored = true;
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

            cluster = parsed;
        }
        catch (Exception exception)
        {
            _ignored = true;
            _ignoreReason = $"TEST_DATABASE_URL is not a usable PostgreSQL URL ({exception.GetType().Name}).";
            return;
        }

        try
        {
            _adminConnectionString = WithDatabase(cluster, "postgres");
            await using var adminConnection = await NpgsqlDataSource
                .Create(_adminConnectionString)
                .OpenConnectionAsync();
            await using (var drop = new NpgsqlCommand(
                $"DROP DATABASE IF EXISTS \"{_fixtureDatabaseName}\" WITH (FORCE)", adminConnection))
            {
                await drop.ExecuteNonQueryAsync();
            }

            await using (var create = new NpgsqlCommand(
                $"CREATE DATABASE \"{_fixtureDatabaseName}\"", adminConnection))
            {
                await create.ExecuteNonQueryAsync();
            }
            _fixtureDatabaseCreated = true;

            await ConfigureDatabaseAsync(adminConnection, _fixtureDatabaseName);
        }
        catch (PostgresException exception) when (exception.SqlState == "42501")
        {
            _ignored = true;
            _ignoreReason = "TEST_DATABASE_URL credentials cannot create disposable databases (CREATEDB required).";
            return;
        }

        _dataSource = NpgsqlDataSource.Create(WithDatabase(cluster, _fixtureDatabaseName));
        await Backend.Database.PostgresMigrationRunner.RunAsync(
            _dataSource, NullLogger.Instance, CancellationToken.None);
    }

    /// <summary>
    /// Runs after the disposable database is created but before the migration
    /// stream is deployed, so subclasses can set database-level options (for
    /// example the session time zone) that must be in effect for the schema
    /// and every later connection.
    /// </summary>
    protected virtual Task ConfigureDatabaseAsync(
        NpgsqlConnection adminConnection, string databaseName) => Task.CompletedTask;

    [OneTimeTearDown]
    public async Task DisposePostgresFixtureAsync()
    {
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
            _dataSource = null;
        }

        if (!_cleanupFixtureDatabase || !_fixtureDatabaseCreated || _adminConnectionString is null)
        {
            return;
        }

        await using var adminDataSource = NpgsqlDataSource.Create(_adminConnectionString);
        await using var adminConnection = await adminDataSource.OpenConnectionAsync();
        await using var drop = new NpgsqlCommand(
            $"DROP DATABASE IF EXISTS \"{_fixtureDatabaseName}\" WITH (FORCE)", adminConnection);
        await drop.ExecuteNonQueryAsync();
        _fixtureDatabaseCreated = false;
    }

    protected async Task ExecuteAsync(string sql, params object[] parameters)
    {
        await using var connection = await DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter);
        }

        await command.ExecuteNonQueryAsync();
    }

    protected async Task<object?> ScalarAsync(string sql, params object[] parameters)
    {
        await using var connection = await DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter);
        }

        return await command.ExecuteScalarAsync();
    }

    protected async Task<long> CountAsync(string sql, params object[] parameters) =>
        Convert.ToInt64(await ScalarAsync(sql, parameters), System.Globalization.CultureInfo.InvariantCulture);

    private static string WithDatabase(NpgsqlConnectionStringBuilder source, string database) =>
        new NpgsqlConnectionStringBuilder
        {
            Host = source.Host,
            Port = source.Port,
            Username = source.Username,
            Password = source.Password,
            SslMode = source.SslMode,
            Database = database,
        }.ConnectionString;
}
