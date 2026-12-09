using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;

namespace Tests.Integration;

/// <summary>
/// Bearer-token boundary tests (backend architecture audit, Phase 6): the API
/// must reject tokens with a wrong issuer/audience/signature/lifetime/key,
/// missing `oid`/`iat`, an untrusted client, or a missing delegated scope with
/// 401, and report 503 when the identity provider cannot be reached. The
/// provider is an in-process throwaway JWKS/discovery endpoint; no staging or
/// production configuration is claimed by these fixtures.
/// </summary>
[Category("Integration")]
public sealed class OidcTokenBoundaryTests
{
    private const string Audience = "ghe-test-api-audience";
    private const string ClientId = "test-spa-client-id";
    private const string Scope = "access_as_user";

    private sealed record TestKey(string Kid, RSA Key);

    // Mutable published set so rotation can be exercised: the JWKS endpoint
    // always serves the current list and tokens are minted with MintKey.
    private static readonly List<TestKey> PublishedKeys = [];
    private static TestKey MintKey = null!;
    private static WebApplication? Provider;
    private static string Authority = "";

    [OneTimeSetUp]
    public async Task StartProviderAsync()
    {
        var port = FreePort();
        Authority = $"http://127.0.0.1:{port}";
        MintKey = new TestKey(Guid.NewGuid().ToString(), RSA.Create(2048));
        PublishedKeys.Add(MintKey);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls(Authority);
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.MapGet("/.well-known/openid-configuration", () => Results.Json(new
        {
            issuer = Authority,
            jwks_uri = $"{Authority}/.well-known/jwks.json",
            id_token_signing_alg_values_supported = new[] { "RS256" },
            token_endpoint_auth_methods_supported = new[] { "none" },
            response_types_supported = new[] { "id_token" },
            subject_types_supported = new[] { "public" },
        }));
        app.MapGet("/.well-known/jwks.json", () =>
        {
            TestKey[] keys;
            lock (PublishedKeys)
            {
                keys = PublishedKeys.ToArray();
            }

            return Results.Json(new
            {
                keys = keys.Select(key =>
                {
                    var parameters = key.Key.ExportParameters(false);
                    return new
                    {
                        kty = "RSA",
                        n = Base64Url(parameters.Modulus!),
                        e = Base64Url(parameters.Exponent!),
                        kid = key.Kid,
                        alg = "RS256",
                        use = "sig",
                    };
                }),
            });
        });
        await app.StartAsync();
        Provider = app;
    }

    [OneTimeTearDown]
    public async Task StopProviderAsync()
    {
        if (Provider is not null)
        {
            await Provider.StopAsync();
            await Provider.DisposeAsync();
            Provider = null;
        }

        lock (PublishedKeys)
        {
            foreach (var key in PublishedKeys) key.Key.Dispose();
            PublishedKeys.Clear();
        }
    }

    [Test]
    public async Task Valid_token_passes_the_authentication_boundary()
    {
        using var factory = new GheFactory(Authority);
        using var client = factory.CreateClient();
        using var response = await client.SendAsync(WithToken(MintToken()));
        // Past authentication the request may fail on database resolution;
        // only a 401 would mean the token boundary rejected a valid token.
        Assert.That(response.StatusCode, Is.Not.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task Key_rotation_refreshes_cached_signing_keys()
    {
        using var factory = new GheFactory(Authority);
        using var client = factory.CreateClient();

        // Prime the JWKS cache with the current key.
        var previous = MintKey;
        using var before = await client.SendAsync(WithToken(MintToken()));
        Assert.That(before.StatusCode, Is.Not.EqualTo(HttpStatusCode.Unauthorized));

        // Rotate: the published set now contains only a fresh key.
        var rotated = new TestKey(Guid.NewGuid().ToString(), RSA.Create(2048));
        lock (PublishedKeys)
        {
            PublishedKeys.Clear();
            PublishedKeys.Add(rotated);
        }

        MintKey = rotated;

        // An unknown key id triggers a JWKS refresh, so the new key is accepted.
        using var after = await client.SendAsync(WithToken(MintToken()));
        Assert.That(after.StatusCode, Is.Not.EqualTo(HttpStatusCode.Unauthorized),
            "the rotated signing key must be picked up");

        // The retired key is no longer published and its tokens are rejected.
        using var retired = await client.SendAsync(WithToken(MintToken("valid", previous)));
        Assert.That(retired.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [TestCase("wrong-issuer")]
    [TestCase("wrong-audience")]
    [TestCase("wrong-signing-key")]
    [TestCase("expired")]
    [TestCase("unknown-key-id")]
    [TestCase("missing-oid")]
    [TestCase("missing-iat")]
    [TestCase("untrusted-client")]
    [TestCase("missing-scope")]
    [TestCase("bad-algorithm")]
    public async Task Invalid_token_is_rejected_with_401(string scenario)
    {
        using var factory = new GheFactory(Authority);
        using var client = factory.CreateClient();
        using var response = await client.SendAsync(WithToken(MintToken(scenario)));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), scenario);
    }

    [Test]
    public async Task Unreachable_provider_is_a_retryable_503()
    {
        var deadAuthority = $"http://127.0.0.1:{FreePort()}";
        using var factory = new GheFactory(deadAuthority);
        using var client = factory.CreateClient();
        using var response = await client.SendAsync(WithToken(MintToken()));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
    }

    private static HttpRequestMessage WithToken(string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/declarations");
        request.Headers.Authorization = new("Bearer", token);
        return request;
    }

    private static string MintToken(string scenario = "valid", TestKey? signingKey = null)
    {
        var key = signingKey ?? MintKey;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = new Dictionary<string, object>
        {
            ["alg"] = scenario == "bad-algorithm" ? "HS256" : "RS256",
            ["typ"] = "JWT",
            ["kid"] = scenario == "unknown-key-id" ? Guid.NewGuid().ToString() : key.Kid,
        };
        var payload = new Dictionary<string, object>
        {
            ["iss"] = scenario == "wrong-issuer" ? "https://wrong.example.test" : Authority,
            ["aud"] = scenario == "wrong-audience" ? "wrong-audience" : Audience,
            ["exp"] = scenario == "expired" ? now - 600 : now + 3600,
            ["azp"] = scenario == "untrusted-client" ? "untrusted-client" : ClientId,
            ["scp"] = scenario == "missing-scope" ? "other_scope" : Scope,
            ["name"] = "Boundary User",
            ["oid"] = "test-oid-boundary",
        };
        if (scenario != "missing-iat")
        {
            payload["iat"] = now;
        }

        if (scenario == "missing-oid")
        {
            payload.Remove("oid");
        }

        var signingInput =
            $"{Base64Url(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(header)))}.{Base64Url(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)))}";
        byte[] signature;
        if (scenario == "bad-algorithm")
        {
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes("test-hs256-secret"));
            signature = hmac.ComputeHash(Encoding.ASCII.GetBytes(signingInput));
        }
        else if (scenario == "wrong-signing-key")
        {
            using var otherKey = RSA.Create(2048);
            signature = otherKey.SignData(
                Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        else
        {
            signature = key.Key.SignData(
                Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }

        return $"{signingInput}.{Base64Url(signature)}";
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class GheFactory(string authority) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.UseSetting("environment", "Development");
            builder.UseSetting("OIDC_AUTHORITY", authority);
            builder.UseSetting("OIDC_ISSUER", authority);
            builder.UseSetting("OIDC_AUDIENCE", Audience);
            builder.UseSetting("OIDC_ALLOWED_CLIENT_IDS", ClientId);
            builder.UseSetting("OIDC_REQUIRED_SCOPE", Scope);
        }
    }
}
