using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using GheFixtures;
using Microsoft.AspNetCore.Http.Json;

return await FixtureHost.RunAsync(args);

internal static class FixtureHost
{
    public static async Task<int> RunAsync(string[] args)
    {
        var command = args.Length > 0 ? args[0] : "serve";
        return command switch
        {
            "serve" => await ServeAsync(args[1..]),
            "seed" => await SeedCommand.RunAsync(args[1..]),
            _ => Usage(),
        };
    }

    private static int Usage()
    {
        Console.Error.WriteLine("usage: GheFixtures serve | seed");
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

        var certificate = LoadCertificate();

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
            options.Listen(IPAddress.Loopback, jwksUri.Port);
            options.Listen(IPAddress.Loopback, inboxUri.Port);
            if (hisHost == "localhost")
            {
                options.ListenLocalhost(hisPort, listen => listen.UseHttps(certificate));
            }
            else
            {
                options.Listen(IPAddress.Parse(hisHost), hisPort, listen => listen.UseHttps(certificate));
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
        await app.RunAsync();
        return 0;
    }

    private static X509Certificate2 LoadCertificate()
    {
        var certPath = FixtureEnv.Get("GHE_E2E_SMTP_CERT")
            ?? throw new InvalidOperationException("GHE_E2E_SMTP_CERT is required");
        var keyPath = FixtureEnv.Get("GHE_E2E_SMTP_KEY")
            ?? throw new InvalidOperationException("GHE_E2E_SMTP_KEY is required");
        var pem = X509Certificate2.CreateFromPemFile(certPath, keyPath);
        // Re-import through PKCS#12 so SslStream/Kestrel get a usable key on
        // every platform (ephemeral PEM keys are not accepted everywhere).
        return X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), password: null);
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
