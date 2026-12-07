using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GheFixtures;

/// <summary>
/// Throwaway OIDC/JWKS test provider (port of
/// <c>NodejsBackend/src/test-utils/test-jwks-server.ts</c>). Test-only: it
/// generates a fresh RSA key per run, serves discovery/JWKS documents, and
/// mints controlled RS256 tokens over <c>POST /test-token</c>. Production
/// points OIDC_AUTHORITY at the real tenant and never uses this tool.
/// </summary>
public sealed class TestJwksProvider
{
    public const string DefaultAudience = "ghe-test-api-audience";

    private readonly RSA _rsa = RSA.Create(2048);

    public TestJwksProvider(string issuer)
    {
        Issuer = issuer.TrimEnd('/');
        Kid = Guid.NewGuid().ToString();
    }

    public string Issuer { get; }
    public string Kid { get; }
    public string Audience { get; } = DefaultAudience;
    public string ClientId { get; } = Environment.GetEnvironmentVariable("TEST_JWKS_CLIENT_ID")?.Trim() is { Length: > 0 } client
        ? client
        : "test-spa-client-id";
    public string RequiredScope { get; } = Environment.GetEnvironmentVariable("TEST_JWKS_SCOPE")?.Trim() is { Length: > 0 } scope
        ? scope
        : "access_as_user";

    public string PublicJwksJson()
    {
        var parameters = _rsa.ExportParameters(includePrivateParameters: false);
        return new JsonObject
        {
            ["keys"] = new JsonArray(new JsonObject
            {
                ["kty"] = "RSA",
                ["n"] = Base64Url(parameters.Modulus!),
                ["e"] = Base64Url(parameters.Exponent!),
                ["kid"] = Kid,
                ["alg"] = "RS256",
                ["use"] = "sig",
            }),
        }.ToJsonString();
    }

    public string DiscoveryJson() => new JsonObject
    {
        ["issuer"] = Issuer,
        ["jwks_uri"] = $"{Issuer}/.well-known/jwks.json",
        ["id_token_signing_alg_values_supported"] = new JsonArray("RS256"),
        ["token_endpoint_auth_methods_supported"] = new JsonArray("none"),
        ["claims_supported"] = new JsonArray("iss", "aud", "exp", "iat", "oid", "email", "name", "azp", "scp"),
        ["response_types_supported"] = new JsonArray("id_token"),
        ["subject_types_supported"] = new JsonArray("public"),
    }.ToJsonString();

    /// <summary>Mints a test access token with the same defaults as the Node helper.</summary>
    public string SignToken(JsonObject claims)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = new JsonObject
        {
            ["alg"] = "RS256",
            ["typ"] = "JWT",
            ["kid"] = Kid,
        };
        var payload = new JsonObject
        {
            ["iss"] = StringClaim(claims, "iss") ?? Issuer,
            ["aud"] = StringClaim(claims, "aud") ?? Audience,
            ["iat"] = now,
            ["exp"] = now + (NumberClaim(claims, "expOffsetSec") ?? 3600),
            ["name"] = StringClaim(claims, "name") ?? "Test User",
            ["azp"] = StringClaim(claims, "azp") ?? ClientId,
            ["scp"] = StringClaim(claims, "scp") ?? RequiredScope,
        };

        var email = StringClaim(claims, "email");
        if (email is not null)
        {
            payload["email"] = email;
        }

        if (claims["noOid"]?.GetValue<bool>() != true)
        {
            payload["oid"] = StringClaim(claims, "oid")
                ?? $"test-oid-{System.Text.RegularExpressions.Regex.Replace(email ?? "user", "[^a-z0-9]", "-", System.Text.RegularExpressions.RegexOptions.IgnoreCase)}";
        }

        var signingInput = $"{Base64Url(Encoding.UTF8.GetBytes(header.ToJsonString()))}.{Base64Url(Encoding.UTF8.GetBytes(payload.ToJsonString()))}";
        var signature = _rsa.SignData(
            Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{signingInput}.{Base64Url(signature)}";
    }

    private static string? StringClaim(JsonObject claims, string name) =>
        claims[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static long? NumberClaim(JsonObject claims, string name) =>
        claims[name] is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
