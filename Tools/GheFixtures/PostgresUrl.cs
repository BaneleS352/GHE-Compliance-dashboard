using Npgsql;

namespace GheFixtures;

/// <summary>Converts the Node-style PostgreSQL URL used by the seed/test harness into an Npgsql connection string.</summary>
internal static class PostgresUrl
{
    public static string Parse(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "postgres" && uri.Scheme != "postgresql") ||
            string.IsNullOrEmpty(uri.Host))
        {
            throw new InvalidOperationException("DATABASE_URL must be a postgres(ql) URL");
        }

        var userInfo = uri.UserInfo.Split(':', 2);
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.IsDefaultPort ? 5432 : uri.Port,
            Database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')),
            Username = userInfo.Length > 0 ? Uri.UnescapeDataString(userInfo[0]) : "",
            Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : "",
        };

        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pieces = part.Split('=', 2);
            var key = Uri.UnescapeDataString(pieces[0]);
            var value = pieces.Length == 2 ? Uri.UnescapeDataString(pieces[1]) : "";
            switch (key.ToLowerInvariant())
            {
                case "schema":
                    break;
                case "sslmode":
                    builder.SslMode = value.ToLowerInvariant() switch
                    {
                        "disable" => SslMode.Disable,
                        "require" => SslMode.Require,
                        "prefer" => SslMode.Prefer,
                        "verify-ca" or "verifyca" => SslMode.VerifyCA,
                        "verify-full" or "verifyfull" => SslMode.VerifyFull,
                        _ => throw new InvalidOperationException("Unsupported sslmode in DATABASE_URL"),
                    };
                    break;
                case "connection_limit":
                    if (int.TryParse(value, out var limit) && limit > 0)
                    {
                        builder.MaxPoolSize = limit;
                    }

                    break;
            }
        }

        return builder.ConnectionString;
    }
}
