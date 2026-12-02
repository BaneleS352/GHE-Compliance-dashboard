using System.Globalization;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;

namespace Backend.Authentication;

public static class OidcBearerRegistration
{
    private const string MissingHeader = "Missing or invalid authorization header";
    private const string InvalidToken = "Invalid or expired token";
    private const string MissingObjectId = "Token is missing the Entra object identifier";
    private const string UntrustedClient = "Token was issued to an untrusted client application";
    private const string MissingScope = "Token does not include the required delegated API scope";
    private const string ProviderUnavailable = "Identity provider is temporarily unavailable";
    private const string UnknownSigningKey = "Token signing key is not recognized; sign in again";

    public static IServiceCollection AddGheOidcBearer(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        var settings = ReadSettings(configuration, environment);

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.Authority = settings.Authority;
                options.Audience = settings.Audience;
                options.RequireHttpsMetadata = settings.AuthorityUri.Scheme == Uri.UriSchemeHttps;
                options.MapInboundClaims = false;
                options.SaveToken = false;
                options.RefreshOnIssuerKeyNotFound = true;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    ValidateIssuer = true,
                    ValidIssuer = settings.Issuer,
                    ValidateAudience = true,
                    ValidAudience = settings.Audience,
                    ValidateLifetime = true,
                    RequireExpirationTime = true,
                    RequireSignedTokens = true,
                    ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                    ClockSkew = TimeSpan.Zero,
                };
                options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        var principal = context.Principal;
                        var objectId = principal?.FindFirst("oid")?.Value;
                        if (string.IsNullOrWhiteSpace(objectId))
                        {
                            context.Fail(MissingObjectId);
                            return Task.CompletedTask;
                        }

                        var issuedAt = principal?.FindFirst("iat")?.Value;
                        if (!long.TryParse(issuedAt, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                        {
                            context.Fail("Token issued-at claim is missing or invalid");
                            return Task.CompletedTask;
                        }

                        var clientId = principal?.FindFirst("azp")?.Value;
                        if (string.IsNullOrWhiteSpace(clientId) || !settings.AllowedClientIds.Contains(clientId))
                        {
                            context.Fail(UntrustedClient);
                            return Task.CompletedTask;
                        }

                        var scopes = principal?.FindFirst("scp")?.Value
                            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            ?? [];
                        if (!scopes.Contains(settings.RequiredScope, StringComparer.Ordinal))
                        {
                            context.Fail(MissingScope);
                        }

                        return Task.CompletedTask;
                    },
                    OnChallenge = async context =>
                    {
                        context.HandleResponse();
                        var failure = context.AuthenticateFailure;
                        var transient = HasTransientProviderFailure(failure);
                        var error = transient
                            ? ProviderUnavailable
                            : failure?.Message switch
                            {
                                MissingObjectId => MissingObjectId,
                                UntrustedClient => UntrustedClient,
                                MissingScope => MissingScope,
                                "Token issued-at claim is missing or invalid" => "Invalid or expired token",
                                _ when HasUnknownSigningKey(failure) => UnknownSigningKey,
                                _ when string.IsNullOrWhiteSpace(context.Request.Headers.Authorization) => MissingHeader,
                                _ => InvalidToken,
                            };

                        context.Response.StatusCode = transient
                            ? StatusCodes.Status503ServiceUnavailable
                            : StatusCodes.Status401Unauthorized;
                        await context.Response.WriteAsJsonAsync(new { error }, context.HttpContext.RequestAborted);
                    },
                };
            });

        services.AddAuthorization(options =>
        {
            options.FallbackPolicy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build();
        });

        return services;
    }

    private static OidcSettings ReadSettings(IConfiguration configuration, IHostEnvironment environment)
    {
        var authority = Required(configuration, "OIDC_AUTHORITY").Trim().TrimEnd('/');
        var audience = Required(configuration, "OIDC_AUDIENCE").Trim();
        var issuer = (configuration["OIDC_ISSUER"] ?? authority).Trim();
        var allowedClientIds = Required(configuration, "OIDC_ALLOWED_CLIENT_IDS")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var requiredScope = Required(configuration, "OIDC_REQUIRED_SCOPE").Trim();
        var localAuthEnabled = ReadBoolean(configuration["LOCAL_AUTH_ENABLED"], "LOCAL_AUTH_ENABLED");

        if (audience.Length == 0 || issuer.Length == 0 || requiredScope.Length == 0 || allowedClientIds.Length == 0)
        {
            throw new InvalidOperationException("OIDC audience, issuer, allowed clients, and required scope must be configured.");
        }

        if (localAuthEnabled && environment.IsProduction())
        {
            throw new InvalidOperationException("LOCAL_AUTH_ENABLED must remain disabled in Production.");
        }

        var authorityUri = ParseIdentityUrl(authority, "OIDC_AUTHORITY");
        var issuerUri = ParseIdentityUrl(issuer, "OIDC_ISSUER");
        ValidateTransport(authorityUri, "OIDC_AUTHORITY", environment);
        ValidateTransport(issuerUri, "OIDC_ISSUER", environment);

        return new OidcSettings(authority, audience, issuer, allowedClientIds, requiredScope, authorityUri);
    }

    private static Uri ParseIdentityUrl(string value, string settingName)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            uri.UserInfo.Length > 0 ||
            uri.Query.Length > 0 ||
            uri.Fragment.Length > 0)
        {
            throw new InvalidOperationException($"{settingName} must be an absolute HTTP(S) issuer URL without credentials, query, or fragment.");
        }

        return uri;
    }

    private static void ValidateTransport(Uri uri, string settingName, IHostEnvironment environment)
    {
        if (uri.Scheme == Uri.UriSchemeHttps)
        {
            return;
        }

        if (environment.IsDevelopment() && uri.IsLoopback)
        {
            return;
        }

        throw new InvalidOperationException($"{settingName} must use HTTPS outside a loopback Development provider.");
    }

    private static string Required(IConfiguration configuration, string name)
    {
        var value = configuration[name];
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{name} is required.");
        }

        return value;
    }

    private static bool ReadBoolean(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (bool.TryParse(value, out var enabled))
        {
            return enabled;
        }

        throw new InvalidOperationException($"{name} must be 'true' or 'false'.");
    }

    private static bool HasTransientProviderFailure(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException or TaskCanceledException or IOException or SocketException or AuthenticationException)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasUnknownSigningKey(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SecurityTokenSignatureKeyNotFoundException)
            {
                return true;
            }
        }

        return false;
    }

    private sealed record OidcSettings(
        string Authority,
        string Audience,
        string Issuer,
        string[] AllowedClientIds,
        string RequiredScope,
        Uri AuthorityUri);
}
