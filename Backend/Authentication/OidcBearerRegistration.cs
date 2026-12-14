using System.Globalization;
using Backend.Configuration;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;

namespace Backend.Authentication;

public static partial class OidcBearerRegistration
{
    public const string ProviderScheme = JwtBearerDefaults.AuthenticationScheme;
    public const string LocalScheme = "LocalBearer";
    public const string MultiScheme = "MultiBearer";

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

        var builder = services.AddAuthentication(options =>
        {
            if (settings.LocalAuthEnabled)
            {
                // Nonproduction local employee tokens (issuer `ghe-local`) ride
                // the same Authorization header; scheme selection reads the
                // unvalidated issuer hint and the selected scheme performs the
                // real validation (plan §Stage 1).
                options.DefaultScheme = MultiScheme;
                options.DefaultChallengeScheme = MultiScheme;
                options.DefaultSignInScheme = MultiScheme;
            }
            else
            {
                options.DefaultScheme = ProviderScheme;
                options.DefaultChallengeScheme = ProviderScheme;
                options.DefaultSignInScheme = ProviderScheme;
            }
        })
        .AddPolicyScheme(MultiScheme, "GHE bearer", options =>
        {
            options.ForwardDefaultSelector = context => SelectScheme(context, settings.LocalAuthEnabled);
        })
        .AddJwtBearer(ProviderScheme, options =>
        {
            ConfigureProviderBearer(options, settings);
        });

        // Always registered: inert key material when local auth is disabled,
        // but LocalAuthService/HisStaffProvisioningService depend on it and
        // Development validates every registered service at build time.
        var localIssuer = new LocalTokenIssuer();
        services.AddSingleton(localIssuer);

        if (settings.LocalAuthEnabled)
        {
            builder.AddJwtBearer(LocalScheme, options =>
            {
                options.Authority = null;
                options.MapInboundClaims = false;
                options.SaveToken = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = localIssuer.PublicKey,
                    ValidateIssuer = true,
                    ValidIssuer = LocalTokenIssuer.LocalIssuer,
                    ValidateAudience = true,
                    ValidAudience = LocalTokenIssuer.LocalAudience,
                    ValidateLifetime = true,
                    RequireExpirationTime = true,
                    RequireSignedTokens = true,
                    ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                    ClockSkew = TimeSpan.Zero,
                };
                options.Events = new JwtBearerEvents
                {
                    OnChallenge = async context =>
                    {
                        context.HandleResponse();
                        AuthDiagnostics.Log(
                            context.HttpContext, AuthDiagnostics.StageTokenValidation,
                            AuthDiagnostics.OutcomeFailure, "local_token_invalid");
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        await context.Response.WriteAsJsonAsync(
                            new { error = InvalidToken, code = "invalid_token" },
                            context.HttpContext.RequestAborted);
                    },
                };
            });
        }

        services.AddAuthorization(options =>
        {
            options.FallbackPolicy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build();
        });

        return services;
    }

    private static string SelectScheme(HttpContext context, bool localAuthEnabled)
    {
        var authorization = context.Request.Headers.Authorization.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(authorization) || localAuthEnabled is false)
        {
            return ProviderScheme;
        }

        // Scheme routing only: the selected scheme performs full validation.
        var token = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? authorization["Bearer ".Length..].Trim()
            : authorization.Trim();
        var issuerHint = TryReadIssuerClaim(token);
        return issuerHint == LocalTokenIssuer.LocalIssuer ? LocalScheme : ProviderScheme;
    }

    private static string? TryReadIssuerClaim(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Count(character => character == '.') != 2)
        {
            return null;
        }

        try
        {
            var payload = token.Split('.')[1];
            var padded = payload.Replace('-', '+').Replace('_', '/');
            var json = System.Text.Encoding.UTF8.GetString(
                Convert.FromBase64String(padded.PadRight(padded.Length + ((4 - padded.Length % 4) % 4), '=')));
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("iss", out var issuer) &&
                issuer.ValueKind == JsonValueKind.String
                ? issuer.GetString()
                : null;
        }
        catch (FormatException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void ConfigureProviderBearer(JwtBearerOptions options, OidcSettings settings)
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
            TryAllIssuerSigningKeys = false,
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
                if (!transient && HasUnknownSigningKey(failure))
                {
                    transient = await ProviderHasNoSigningKeysAsync(
                        context.Options.ConfigurationManager,
                        context.HttpContext.RequestAborted);
                }

                var reason = transient
                    ? "provider_unavailable"
                    : failure?.Message switch
                    {
                        MissingObjectId => "oid_missing",
                        UntrustedClient => "client_not_allowed",
                        MissingScope => "required_scope_missing",
                        "Token issued-at claim is missing or invalid" => "issued_at_invalid",
                        _ when HasUnknownSigningKey(failure) => "signing_key_not_found",
                        _ when string.IsNullOrWhiteSpace(context.Request.Headers.Authorization) => "bearer_header_missing",
                        _ => ClassifyTokenFailure(failure),
                    };
                AuthDiagnostics.Log(
                    context.HttpContext, AuthDiagnostics.StageTokenValidation,
                    AuthDiagnostics.OutcomeFailure, reason);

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
                await context.Response.WriteAsJsonAsync(
                    new { error, code = reason }, context.HttpContext.RequestAborted);
            },
        };
    }

    private static OidcSettings ReadSettings(IConfiguration configuration, IHostEnvironment environment)
    {
        var authority = Required(configuration, "OIDC_AUTHORITY").Trim().TrimEnd('/');
        var audience = Required(configuration, "OIDC_AUDIENCE").Trim();
        var issuer = RequiredOrFallback(configuration, "OIDC_ISSUER", authority).Trim();
        var allowedClientIds = Required(configuration, "OIDC_ALLOWED_CLIENT_IDS")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var requiredScope = Required(configuration, "OIDC_REQUIRED_SCOPE").Trim();
        var localAuthEnabled = ReadBoolean(configuration[AppSettings.LocalAuthEnabled], "LOCAL_AUTH_ENABLED");

        if (audience.Length == 0 || issuer.Length == 0 || requiredScope.Length == 0 || allowedClientIds.Length == 0)
        {
            throw new InvalidOperationException("OIDC audience, issuer, allowed clients, and required scope must be configured.");
        }

        // Same configuration standard as the operator preflight
        // (Tools/GheDiagnostics): the required scope is the delegated scope
        // name carried in `scp`, and example/placeholder values are rejected.
        if (!ScopeName().IsMatch(requiredScope) || IsPlaceholder(requiredScope))
        {
            throw new InvalidOperationException(
                "OIDC_REQUIRED_SCOPE must be the delegated scope name (letters, digits, '.', '_', '-') without placeholder values.");
        }

        if (IsPlaceholder(audience))
        {
            throw new InvalidOperationException("OIDC_AUDIENCE must not be a placeholder value.");
        }

        if (allowedClientIds.Any(IsPlaceholder))
        {
            throw new InvalidOperationException("OIDC_ALLOWED_CLIENT_IDS must not contain placeholder values.");
        }

        if (localAuthEnabled && environment.IsProduction())
        {
            throw new InvalidOperationException("LOCAL_AUTH_ENABLED must remain disabled in Production.");
        }

        var authorityUri = ParseIdentityUrl(authority, "OIDC_AUTHORITY");
        var issuerUri = ParseIdentityUrl(issuer, "OIDC_ISSUER");
        ValidateTransport(authorityUri, "OIDC_AUTHORITY", environment);
        ValidateTransport(issuerUri, "OIDC_ISSUER", environment);

        return new OidcSettings(
            authority, audience, issuer, allowedClientIds, requiredScope, authorityUri, localAuthEnabled);
    }

    /// <summary>Node parity: an empty-string environment variable must fall
    /// back like an unset one (process.env.X || fallback semantics); C#
    /// null-coalescing does not treat "" as absent.</summary>
    private static string RequiredOrFallback(IConfiguration configuration, string name, string fallback)
    {
        var value = configuration[name];
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }

    /// <summary>Example values such as <c>&lt;scope&gt;</c>, <c>your-tenant</c>,
    /// or <c>replace-with-id</c> must never reach a running host.</summary>
    internal static bool IsPlaceholder(string value) =>
        System.Text.RegularExpressions.Regex.IsMatch(
            value.Trim(), @"<[^>]+>|replace[-_ ]?with|your[-_ ]",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z0-9._-]+$")]
    internal static partial System.Text.RegularExpressions.Regex ScopeName();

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

    private static async Task<bool> ProviderHasNoSigningKeysAsync<TConfiguration>(
        Microsoft.IdentityModel.Protocols.IConfigurationManager<TConfiguration>? configurationManager,
        CancellationToken cancellationToken)
        where TConfiguration : class
    {
        if (configurationManager is null)
        {
            return false;
        }

        try
        {
            var configuration = await configurationManager.GetConfigurationAsync(cancellationToken);
            return configuration is Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectConfiguration
                { SigningKeys.Count: 0 };
        }
        catch (Exception exception) when (HasTransientProviderFailure(exception))
        {
            return true;
        }
    }

    /// <summary>Fixed reason vocabulary for token validation failures; no
    /// token text or claims are inspected beyond the exception type.</summary>
    private static string ClassifyTokenFailure(Exception? exception) => exception switch
    {
        SecurityTokenExpiredException => "token_expired",
        SecurityTokenNotYetValidException => "token_not_yet_valid",
        SecurityTokenSignatureKeyNotFoundException => "signing_key_not_found",
        SecurityTokenInvalidSignatureException => "signature_invalid",
        SecurityTokenInvalidIssuerException => "issuer_mismatch",
        SecurityTokenInvalidAudienceException => "audience_mismatch",
        SecurityTokenInvalidLifetimeException => "lifetime_invalid",
        SecurityTokenNoExpirationException => "expiration_missing",
        SecurityTokenInvalidAlgorithmException => "algorithm_invalid",
        SecurityTokenMalformedException => "token_malformed",
        _ => "invalid_token",
    };

    private sealed record OidcSettings(
        string Authority,
        string Audience,
        string Issuer,
        string[] AllowedClientIds,
        string RequiredScope,
        Uri AuthorityUri,
        bool LocalAuthEnabled);
}
