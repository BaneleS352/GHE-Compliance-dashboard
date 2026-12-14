using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Json;

namespace GheFixtures;

internal static class FixtureEntryPoint
{
    public static async Task<int> Main(string[] args) => await FixtureHost.RunAsync(args);
}

internal static class FixtureHost
{
    public static async Task<int> RunAsync(string[] args)
    {
        var command = args.Length > 0 ? args[0] : "serve";
        return command switch
        {
            "serve" => await ServeAsync(args[1..]),
            "seed" => await SeedCommand.RunAsync(args[1..]),
            "migrate-attachments" => await AttachmentMigrationCommand.RunAsync(args[1..]),
            _ => Usage(),
        };
    }

    private static int Usage()
    {
        Console.Error.WriteLine("usage: GheFixtures serve | seed | migrate-attachments");
        return 2;
    }

    private static async Task<int> ServeAsync(string[] args)
    {
        _ = args;
        var jwksUrl = FixtureEnv.Get("E2E_JWKS_URL") ?? "http://127.0.0.1:55439";
        var emailCaptureUrl = FixtureEnv.Get("E2E_EMAIL_CAPTURE_URL") ?? "http://127.0.0.1:55444";
        var hisHost = FixtureEnv.Get("E2E_HIS_HOST") == "localhost" ? "localhost" : "127.0.0.1";
        var smtpPort = FixtureEnv.Port("E2E_SMTP_PORT", 2525);
        var hisPort = FixtureEnv.Port("E2E_HIS_PORT", 55446);

        var jwksUri = new Uri(jwksUrl);
        var inboxUri = new Uri(emailCaptureUrl);
        // Containers must bind beyond loopback; local runs stay loopback-only.
        var bindHost = FixtureEnv.Get("FIXTURE_BIND_HOST") ?? "127.0.0.1";
        var bindAddress = bindHost == "localhost" ? null : IPAddress.Parse(bindHost);

        // SMTP capture and the HTTPS HIS stub need a TLS certificate. The
        // OIDC provider alone is enough for dummy-user development, so a
        // missing certificate only disables those two services.
        var certificate = LoadCertificate(required: false);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.Configure<JsonOptions>(options =>
        {
            options.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
        });
        builder.WebHost.ConfigureKestrel(options =>
        {
            if (bindAddress is null)
            {
                options.ListenLocalhost(jwksUri.Port);
                options.ListenLocalhost(inboxUri.Port);
            }
            else
            {
                options.Listen(bindAddress, jwksUri.Port);
                options.Listen(bindAddress, inboxUri.Port);
            }

            if (certificate is not null)
            {
                if (hisHost == "localhost")
                {
                    options.ListenLocalhost(hisPort, listen => listen.UseHttps(certificate));
                }
                else
                {
                    options.Listen(IPAddress.Parse(hisHost), hisPort, listen => listen.UseHttps(certificate));
                }
            }
        });

        var app = builder.Build();

        var jwks = new TestJwksProvider(jwksUrl);
        app.MapGet("/discovery/v2.0/keys", () => Results.Text(jwks.PublicJwksJson(), "application/json"));
        app.MapGet("/.well-known/openid-configuration", () => Results.Text(jwks.DiscoveryJson(), "application/json"));
        app.MapGet("/.well-known/jwks.json", () => Results.Text(jwks.PublicJwksJson(), "application/json"));
        app.MapPost("/test-token", async (HttpRequest request) =>
        {
            JsonObject claims = new();
            try
            {
                if (await JsonNode.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted) is JsonObject body)
                {
                    claims = body;
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // Malformed bodies mint a default token, like the Node helper.
            }

            return Results.Text(jwks.SignToken(claims), "text/plain");
        });

        if (certificate is not null)
        {
            var smtp = new SmtpInbox(smtpPort, certificate);
            app.MapGet("/messages", () => Results.Json(smtp.Messages.Select(
                message => new { receivedAt = message.ReceivedAt, raw = message.Raw })));
            app.MapDelete("/messages", () =>
            {
                smtp.Clear();
                return Results.Json(new { cleared = true });
            });

            app.MapMethods("/staff", ["GET"], HisFixture.Handle);

            smtp.Start();
            app.Lifetime.ApplicationStopping.Register(() => smtp.DisposeAsync().AsTask().GetAwaiter().GetResult());
        }

        await app.RunAsync();
        return 0;
    }

    private static X509Certificate2? LoadCertificate(bool required)
    {
        var certPath = FixtureEnv.Get("GHE_E2E_SMTP_CERT");
        var keyPath = FixtureEnv.Get("GHE_E2E_SMTP_KEY");
        if (certPath is null && keyPath is null)
        {
            if (required)
            {
                throw new InvalidOperationException("GHE_E2E_SMTP_CERT and GHE_E2E_SMTP_KEY are required");
            }

            return null;
        }

        if (certPath is null || keyPath is null)
        {
            throw new InvalidOperationException("GHE_E2E_SMTP_CERT and GHE_E2E_SMTP_KEY must be configured together");
        }

        var pem = X509Certificate2.CreateFromPemFile(certPath, keyPath);
        // Re-import through PKCS#12 so SslStream/Kestrel get a usable key on
        // every platform. Windows Schannel needs a user key container for a
        // server certificate; omit PersistKeySet so disposal removes it.
        return X509CertificateLoader.LoadPkcs12(
            pem.Export(X509ContentType.Pkcs12), password: null,
            keyStorageFlags: OperatingSystem.IsWindows()
                ? X509KeyStorageFlags.UserKeySet
                : X509KeyStorageFlags.EphemeralKeySet);
    }
}

internal static class FixtureEnv
{
    public static string? Get(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    public static int Port(string name, int fallback)
    {
        var raw = Get(name);
        if (raw is null)
        {
            return fallback;
        }

        if (!int.TryParse(raw, out var port) || port is < 1 or > 65535)
        {
            throw new InvalidOperationException($"{name} must be a TCP port");
        }

        return port;
    }
}
