using System.Net;
using Azure.Storage.Blobs;
using Npgsql;

namespace GheDiagnostics;

internal static class DiagnosticEntryPoint
{
    public static async Task<int> Main(string[] args) =>
        await DiagnosticCli.RunAsync(args, Console.Out, Console.Error);
}

/// <summary>
/// Operator preflight CLI. Every check is read-only by default; only
/// <c>smtp --send-test --to &lt;address&gt;</c> causes an external side effect.
/// Exit codes: 0 all stages passed, 1 a stage failed, 2 usage/configuration.
/// </summary>
internal static class DiagnosticCli
{
    private static readonly System.Text.RegularExpressions.Regex EmployeeCodePattern =
        new(@"^[A-Za-z0-9_-][A-Za-z0-9_./-]{0,63}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length == 0)
        {
            Usage(error);
            return 2;
        }

        var check = args[0];
        var options = ParseOptions(args[1..]);
        var config = DiagnosticConfig.Load(
            ".env",
            "Enterprise Compliance Platform/.env.local",
            "Enterprise Compliance Platform/.env");
        var caFile = options.GetValueOrDefault("ca");

        try
        {
            DiagnosticReport? report = check switch
            {
                "smtp" => await SmtpDiagnostic.RunAsync(
                    new SmtpProbeSettings(
                        config["SMTP_HOST"] ?? "",
                        ParsePort(config["SMTP_PORT"]),
                        config["SMTP_FROM"] ?? "",
                        config["SMTP_USERNAME"],
                        config["SMTP_PASSWORD"]),
                    sendTest: options.ContainsKey("send-test"),
                    recipient: options.GetValueOrDefault("to"),
                    caFile,
                    CancellationToken.None),
                "his" => await HisDiagnostic.RunWithLookupsAsync(
                    CreateHttpClient(caFile),
                    new HisProbeSettings(
                        config["HIS_BASE_URL"] ?? config["STAFF_API_ENDPOINT"] ?? "",
                        config["HIS_TOKEN"] ?? config["AUTH_TOKEN"],
                        SplitList(config["HIS_ALLOWED_HOSTS"] ?? config["STAFF_API_ALLOWED_HOSTS"] ?? ""),
                        config["AUTH_TOKEN_HEADER"] ?? "Authorization",
                        config["AUTH_TOKEN_SCHEME"] ?? "Bearer"),
                    HisLookups(options, config),
                    CancellationToken.None),
                "oidc" => await OidcDiagnostic.RunAsync(
                    CreateHttpClient(caFile),
                    new OidcProbeSettings(
                        config["OIDC_AUTHORITY"] ?? "",
                        string.IsNullOrWhiteSpace(config["OIDC_ISSUER"])
                            ? config["OIDC_AUTHORITY"] ?? ""
                            : config["OIDC_ISSUER"]!,
                        config["OIDC_AUDIENCE"],
                        config["OIDC_ALLOWED_CLIENT_IDS"] ?? config["OIDC_ALLOWED_CLIENTS"],
                        config["OIDC_REQUIRED_SCOPE"],
                        config["VITE_ENTRA_CLIENT_ID"],
                        config["VITE_ENTRA_AUTHORITY"],
                        config["VITE_ENTRA_API_SCOPE"],
                        config["VITE_ENTRA_REDIRECT_URI"] ?? config["SPA_REDIRECT_URI"] ??
                            (string.Equals(config["BACKEND_ENVIRONMENT"] ?? config["ASPNETCORE_ENVIRONMENT"], "Production", StringComparison.OrdinalIgnoreCase)
                                ? null : "http://localhost:5173"),
                        config["VITE_ENTRA_CLIENT_SECRET"] ?? config["VITE_CLIENT_SECRET"],
                        config["ENTRA_GRAPH_ACCESS_TOKEN"],
                        !string.Equals(config["BACKEND_ENVIRONMENT"] ?? config["ASPNETCORE_ENVIRONMENT"], "Production", StringComparison.OrdinalIgnoreCase),
                        options.GetValueOrDefault("app-origin")),
                    CancellationToken.None),
                "email-db" => await EmailDatabaseDiagnostic.RunAsync(
                    NpgsqlDataSource.Create(PostgresConnectionString(
                        config["DATABASE_URL"]
                        ?? throw new InvalidOperationException("DATABASE_URL is required for the email-db check."))),
                    CancellationToken.None),
                "azurite" => await AzuriteDiagnostic.RunAsync(
                    new BlobServiceClient(
                        config["AZURITE_CONNECTION_STRING"]
                        ?? throw new InvalidOperationException("AZURITE_CONNECTION_STRING is required for the azurite check.")),
                    config["AZURITE_CONTAINER"] ?? "ghe-attachments",
                    CancellationToken.None),
                _ => null,
            };

            if (report is null)
            {
                Usage(error);
                return 2;
            }

            report.WriteTo(output);
            return report.Passed ? 0 : 1;
        }
        catch (InvalidOperationException exception)
        {
            error.WriteLine($"[configuration] {exception.Message}");
            return 2;
        }
    }

    private static HttpClient CreateHttpClient(string? caFile)
    {
        var ca = CertificateTrust.LoadCa(caFile);
        var handler = new HttpClientHandler
        {
            // The checks must observe redirects instead of following them.
            AllowAutoRedirect = false,
        };
        if (ca is not null)
        {
            handler.ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
                CertificateTrust.Validate(certificate, errors, ca);
        }

        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
    }

    private static Dictionary<string, string?> ParseOptions(string[] args)
    {
        var options = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < args.Length; index++)
        {
            var argument = args[index];
            if (!argument.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            var equals = argument.IndexOf('=', 2);
            if (equals >= 0)
            {
                options[argument[2..equals]] = argument[(equals + 1)..];
                continue;
            }

            var key = argument[2..];
            if (index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                options[key] = args[index + 1];
                index++;
            }
            else
            {
                options[key] = null;
            }
        }

        return options;
    }

    private static int ParsePort(string? value) =>
        int.TryParse(value, out var port) && port is > 0 and <= 65535 ? port : 587;

    private static string[] SplitList(string value) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal static IReadOnlyDictionary<string, string> HisLookups(
        IReadOnlyDictionary<string, string?> options, DiagnosticConfig config)
    {
        var lookups = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new[] { "employee-code", "employee-id", "email", "name" };
        var hasLookupFlag = flags.Any(options.ContainsKey) || options.ContainsKey("employee");

        foreach (var flag in flags)
        {
            if (!options.TryGetValue(flag, out var raw))
                continue;
            var value = raw?.Trim();
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"--{flag} requires a value.");

            switch (flag)
            {
                case "employee-code":
                case "employee-id":
                    if (!EmployeeCodePattern.IsMatch(value))
                        throw new InvalidOperationException($"--{flag} must be 1–64 characters using letters, digits, underscore, hyphen, period, or slash.");
                    lookups[flag == "employee-code" ? "employeeCode" : "employeeId"] = value;
                    break;
                case "email":
                    if (!System.Text.RegularExpressions.Regex.IsMatch(value, @"^[^\s@]+@[^\s@]+\.[^\s@]+$"))
                        throw new InvalidOperationException("--email must be a valid email address.");
                    lookups["email"] = value;
                    break;
                case "name":
                    lookups["name"] = value;
                    break;
            }
        }

        if (options.TryGetValue("employee", out var legacyEmployee))
        {
            var value = legacyEmployee?.Trim();
            if (string.IsNullOrWhiteSpace(value) || !EmployeeCodePattern.IsMatch(value))
                throw new InvalidOperationException("--employee must be 1–64 characters using letters, digits, underscore, hyphen, period, or slash.");
            lookups["employeeId"] = value;
        }

        if (!hasLookupFlag)
        {
            var fallbackEmail = config["STAFF_API_EMAIL"]?.Trim();
            if (string.IsNullOrWhiteSpace(fallbackEmail) ||
                !System.Text.RegularExpressions.Regex.IsMatch(fallbackEmail, @"^[^\s@]+@[^\s@]+\.[^\s@]+$"))
            {
                throw new InvalidOperationException(
                    "Provide --employee-code, --employee-id, --email, and/or --name, or configure STAFF_API_EMAIL.");
            }
            lookups["email"] = fallbackEmail;
        }

        return lookups;
    }

    /// <summary>Accepts the Node-style PostgreSQL URL used in .env files or a
    /// native Npgsql connection string.</summary>
    internal static string PostgresConnectionString(string configured)
    {
        if (!configured.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) &&
            !configured.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        {
            return configured;
        }

        if (!Uri.TryCreate(configured, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new InvalidOperationException("DATABASE_URL is not a valid PostgreSQL URL.");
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
            if (key.Equals("sslmode", StringComparison.OrdinalIgnoreCase))
            {
                builder.SslMode = value.ToLowerInvariant() switch
                {
                    "disable" => SslMode.Disable,
                    "require" => SslMode.Require,
                    "prefer" => SslMode.Prefer,
                    "verify-ca" or "verifyca" => SslMode.VerifyCA,
                    "verify-full" or "verifyfull" => SslMode.VerifyFull,
                    _ => throw new InvalidOperationException("DATABASE_URL has an unsupported sslmode."),
                };
            }
        }

        return builder.ConnectionString;
    }

    private static void Usage(TextWriter error)
    {
        error.WriteLine("""
            usage: GheDiagnostics <check> [options]

            checks:
              smtp       SMTP configuration, DNS, TCP, greeting, STARTTLS, TLS, AUTH
                         [--send-test --to <address>] sends one message (opt-in)
              his        HIS lookup; accepts --employee-code <code>, --employee-id <code>, --email <address>, and/or --name <text>
                         Employee codes may use letters, digits, underscore, hyphen, period, or slash (up to 64 characters).
                         --employee <code> remains an alias for --employee-id
              oidc       OIDC discovery/JWKS and a noninteractive authorization probe
              email-db   read-only EmailOutbox schema and enqueue-procedure signature
              azurite    authenticated blob service and container access (read-only)

            common options:
              --ca <pem> trust one additional private CA (hostname checks stay on)

            Configuration is read from the process environment, then .env and the
            frontend .env.local/.env. Values are never printed.
            """);
    }
}
