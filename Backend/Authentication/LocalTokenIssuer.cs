using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;

namespace Backend.Authentication;

/// <summary>
/// Signs the local employee-authentication access tokens (nonproduction
/// only, gated by LOCAL_AUTH_ENABLED). Mirrors Node's `localIdentity`:
/// in-process ephemeral RS256 key, issuer `ghe-local`, audience
/// `ghe-local-api`, client `ghe-local-spa`, scope `access_as_user`, 15-minute
/// lifetime. Keys never leave the process; the public JWKS is exposed only
/// through the development JWKS endpoint.
/// </summary>
public sealed class LocalTokenIssuer
{
    public const string LocalIssuer = "ghe-local";
    public const string LocalAudience = "ghe-local-api";
    public const string LocalClientId = "ghe-local-spa";
    public const string LocalScope = "access_as_user";
    private const string KeyId = "ghe-local-dev-1";
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(15);

    private readonly RsaSecurityKey _signingKey;
    private readonly JsonWebKey _publicJwk;

    public LocalTokenIssuer()
    {
        var rsa = RSA.Create(2048);
        _signingKey = new RsaSecurityKey(rsa) { KeyId = KeyId };
        var parameters = rsa.ExportParameters(includePrivateParameters: false);
        _publicJwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(
            new RsaSecurityKey(parameters) { KeyId = KeyId });
        _publicJwk.Use = "sig";
        _publicJwk.Alg = "RS256";
    }

    public SigningCredentials SigningCredentials => new(_signingKey, SecurityAlgorithms.RsaSha256);

    public string ExportPublicJwks() =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            keys = new[]
            {
                new
                {
                    kty = _publicJwk.Kty,
                    n = _publicJwk.N,
                    e = _publicJwk.E,
                    kid = _publicJwk.Kid,
                    alg = "RS256",
                    use = "sig",
                },
            },
        });

    public SecurityKey PublicKey => new RsaSecurityKey(rsaClone());

    private RSA rsaClone()
    {
        var parameters = new RSAParameters
        {
            Modulus = Base64UrlEncoder.DecodeBytes(_publicJwk.N),
            Exponent = Base64UrlEncoder.DecodeBytes(_publicJwk.E),
        };
        return RSA.Create(parameters);
    }

    public string SignAccessToken(long subject, string email, string name, string role)
    {
        var now = DateTimeOffset.UtcNow;
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = LocalIssuer,
            Audience = LocalAudience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = now.Add(TokenLifetime).UtcDateTime,
            SigningCredentials = SigningCredentials,
            Claims = new Dictionary<string, object>
            {
                ["oid"] = subject.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["email"] = email,
                ["name"] = name,
                ["azp"] = LocalClientId,
                ["scp"] = LocalScope,
                [ClaimTypes.Role] = role,
            },
        };

        var handler = new JwtSecurityTokenHandler();
        var securityToken = handler.CreateToken(descriptor);
        return handler.WriteToken(securityToken);
    }
}
