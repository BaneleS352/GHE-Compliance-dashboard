using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;

namespace Tests.Integration;

// In-process API smoke checks: verified host posture without a database.
// Correlation header + liveness payload per plan §7 operational checks.
// (Run 2026-12-02 — exception mapping via dedicated middleware.)

/// <summary>
/// In-process API smoke checks (host posture from `production-posture` /
/// `auth-validation` behavior): liveness payload shape, JSON 404 fallback,
/// sanitized 401 challenge, and the `X-Request-Id` correlation header. These
/// run without a database; services are only resolved inside authenticated
/// actions, which never execute for 401/404 paths.
/// </summary>
[Category("Integration")]
public sealed class ApiSmokeTests
{
    private sealed class GheFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // Windows' default EventLog provider requires a registered source
            // and elevated access; neither belongs in an in-process test host.
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.UseSetting("environment", "Development");
            builder.UseSetting("OIDC_AUTHORITY", "https://login.test/ghe");
            builder.UseSetting("OIDC_AUDIENCE", "api://ghe");
            builder.UseSetting("OIDC_ALLOWED_CLIENT_IDS", "spa-client");
            builder.UseSetting("OIDC_REQUIRED_SCOPE", "access_as_user");
        }
    }

    [Test]
    public async Task Health_returns_liveness_payload_with_request_id()
    {
        using var factory = new GheFactory();
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/health");

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Headers.Contains("X-Request-Id"), Is.True);
        });

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Multiple(() =>
        {
            Assert.That(body.RootElement.GetProperty("status").GetString(), Is.EqualTo("ok"));
            Assert.That(body.RootElement.TryGetProperty("timestamp", out _), Is.True);
            // Liveness only: no dependency/config disclosure.
            Assert.That(body.RootElement.EnumerateObject().Select(property => property.Name).ToList(),
                Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task Unknown_route_returns_json_404()
    {
        using var factory = new GheFactory();
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/definitely-not-here");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(body.RootElement.GetProperty("error").GetString(), Is.EqualTo("Not found"));
        });
    }

    [Test]
    public async Task Protected_route_without_token_returns_sanitized_401_challenge()
    {
        using var factory = new GheFactory();
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/declarations");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            var error = body.RootElement.GetProperty("error").GetString();
            Assert.That(error, Is.Not.Empty);
            Assert.That(error, Does.Not.Contain("Bearer"), "challenge must not leak configuration");
        });
    }

    [Test]
    public async Task Health_response_declares_safe_security_headers()
    {
        using var factory = new GheFactory();
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/health");

        Assert.Multiple(() =>
        {
            Assert.That(response.Headers.Contains("X-Content-Type-Options"), Is.True);
            Assert.That(response.Headers.Contains("X-Frame-Options"), Is.True);
            Assert.That(response.Headers.Contains("Referrer-Policy"), Is.True);
        });
    }

    [Test]
    public async Task Health_responses_are_rate_limit_tolerant()
    {
        using var factory = new GheFactory();
        using var client = factory.CreateClient();

        // A small burst must stay well inside the global budget and never 500.
        for (var request = 0; request < 10; request++)
        {
            using var response = await client.GetAsync("/api/health");
            Assert.That((int)response.StatusCode, Is.LessThan(500));
        }
    }
}
