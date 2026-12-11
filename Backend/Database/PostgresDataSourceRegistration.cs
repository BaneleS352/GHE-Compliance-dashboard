using Npgsql;
using Backend.Configuration;

namespace Backend.Database;

public static class PostgresDataSourceRegistration
{
    public static IServiceCollection AddPostgresDataSource(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment,
        bool isRequired = false)
    {
        var configured = isRequired
            ? configuration.GetConnectionString("Migration") ?? configuration[AppSettings.DatabaseMigrationUrl]
            : configuration.GetConnectionString("Postgres") ?? configuration[AppSettings.DatabaseUrl];

        if (string.IsNullOrWhiteSpace(configured))
        {
            if (isRequired || !environment.IsDevelopment())
            {
                throw new InvalidOperationException("PostgreSQL connection configuration is required outside Development.");
            }

            return services;
        }

        var settings = BuildConnectionString(configured, configuration, environment);
        services.AddSingleton<NpgsqlDataSource>(_ => NpgsqlDataSource.Create(settings));
        return services;
    }

    private static NpgsqlConnectionStringBuilder BuildConnectionString(
        string configured,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        try
        {
            var builder = configured.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) ||
                configured.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase)
                ? FromPostgresUri(configured)
                : new NpgsqlConnectionStringBuilder(configured);

            builder.Pooling = true;
            builder.MaxPoolSize = PositiveInteger(configuration["Database:MaximumPoolSize"], builder.MaxPoolSize);
            builder.CommandTimeout = 30;
            builder.ApplicationName = "GHE Compliance Dashboard";
            builder.IncludeErrorDetail = false;
            builder.LogParameters = false;
            if (string.IsNullOrWhiteSpace(builder.SearchPath))
            {
                builder.SearchPath = "public";
            }

            if (!string.Equals(builder.SearchPath, "public", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("GHE PostgreSQL connections must use the public schema.");
            }

            if (environment.IsProduction() && builder.SslMode == SslMode.Prefer)
            {
                builder.SslMode = SslMode.VerifyFull;
            }

            if (environment.IsProduction() && builder.SslMode != SslMode.VerifyFull)
            {
                throw new InvalidOperationException("Production PostgreSQL connections must verify the server TLS certificate.");
            }

            if (string.IsNullOrWhiteSpace(builder.Host) || string.IsNullOrWhiteSpace(builder.Database))
            {
                throw new InvalidOperationException("PostgreSQL host and database are required.");
            }

            return builder;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch
        {
            // Do not echo a connection string or credentials in startup errors.
            throw new InvalidOperationException("PostgreSQL connection configuration is invalid.");
        }
    }

    private static NpgsqlConnectionStringBuilder FromPostgresUri(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "postgres" && uri.Scheme != "postgresql") ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            uri.Fragment.Length > 0)
        {
            throw new InvalidOperationException("PostgreSQL connection URI is invalid.");
        }

        var database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
        if (database.Length == 0 || database.Contains('/'))
        {
            throw new InvalidOperationException("PostgreSQL connection URI must name one database.");
        }

        var userInfo = uri.UserInfo.Split(':', 2);
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.IsDefaultPort ? 5432 : uri.Port,
            Database = database,
            Username = userInfo.Length > 0 ? Uri.UnescapeDataString(userInfo[0]) : string.Empty,
            Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : string.Empty,
        };

        foreach (var (key, parameter) in ParseQuery(uri.Query))
        {
            switch (key)
            {
                case "schema":
                    if (!string.Equals(parameter, "public", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("Only the public PostgreSQL schema is supported.");
                    }
                    builder.SearchPath = "public";
                    break;
                case "sslmode":
                    builder.SslMode = ParseSslMode(parameter);
                    break;
                case "connect_timeout":
                case "pool_timeout":
                    if (!int.TryParse(parameter, out var timeout) || timeout <= 0)
                    {
                        throw new InvalidOperationException("PostgreSQL connection timeout is invalid.");
                    }
                    builder.Timeout = timeout;
                    break;
                case "connection_limit":
                    if (!int.TryParse(parameter, out var connectionLimit) || connectionLimit <= 0)
                    {
                        throw new InvalidOperationException("PostgreSQL connection limit is invalid.");
                    }
                    builder.MaxPoolSize = connectionLimit;
                    break;
                default:
                    throw new InvalidOperationException("PostgreSQL connection URI contains an unsupported option.");
            }
        }

        return builder;
    }

    private static SslMode ParseSslMode(string value)
    {
        var normalized = value.Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();

        return normalized switch
        {
            "disable" => SslMode.Disable,
            "allow" => SslMode.Allow,
            "prefer" => SslMode.Prefer,
            "require" => SslMode.Require,
            "verifyca" => SslMode.VerifyCA,
            "verifyfull" => SslMode.VerifyFull,
            _ => throw new InvalidOperationException("PostgreSQL SSL mode is invalid."),
        };
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pieces = part.Split('=', 2);
            var key = Uri.UnescapeDataString(pieces[0].Replace('+', ' ')).Trim();
            var value = pieces.Length == 2
                ? Uri.UnescapeDataString(pieces[1].Replace('+', ' '))
                : string.Empty;

            if (key.Length == 0 || !result.TryAdd(key, value))
            {
                throw new InvalidOperationException("PostgreSQL connection URI contains an invalid or repeated option.");
            }
        }

        return result;
    }

    private static int PositiveInteger(string? configured, int defaultValue)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return defaultValue;
        }

        if (int.TryParse(configured, out var value) && value > 0)
        {
            return value;
        }

        throw new InvalidOperationException("Database:MaximumPoolSize must be a positive integer.");
    }
}
