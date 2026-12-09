using System.Net;
using System.Text.Json;

namespace GheDiagnostics;

public sealed record OidcProbeSettings(
    string Authority,
    string Issuer,
    string? Audience,
    string? AllowedClientIds,
    string? RequiredScope,
    string? SpaClientId,
    string? SpaScope,
    string? RedirectUri);

/// <summary>
/// Read-only OIDC preflight: compares backend/SPA settings, probes discovery
/// metadata and JWKS with verified TLS, and runs a noninteractive
/// authorization probe that expects <c>login_required</c>. It never redeems an
/// authorization code and never prints tokens.
/// </summary>
public static class OidcDiagnostic
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static async Task<DiagnosticReport> RunAsync(
        HttpClient client, OidcProbeSettings settings, CancellationToken cancellationToken)
    {
        var stages = new List<DiagnosticStage>();
        void Stage(string name, bool passed, string code, string? hint = null) =>
            stages.Add(new DiagnosticStage(name, passed, code, hint));

        var authority = settings.Authority.TrimEnd('/');
        var issuer = settings.Issuer.TrimEnd('/');
        var authorityValid = Uri.TryCreate(authority, UriKind.Absolute, out var authorityUri) &&
                             (authorityUri.Scheme == Uri.UriSchemeHttps || authorityUri.Scheme == Uri.UriSchemeHttp) &&
                             authorityUri.UserInfo.Length == 0 &&
                             authorityUri.Query.Length == 0 &&
                             authorityUri.Fragment.Length == 0;
        var issuerMatches = authorityValid && !string.IsNullOrWhiteSpace(issuer) &&
                            string.Equals(issuer, authority, StringComparison.OrdinalIgnoreCase);
        Stage("configuration", authorityValid && issuerMatches,
            !authorityValid ? "invalid_authority" : issuerMatches ? "valid" : "issuer_authority_mismatch",
            "OIDC_ISSUER must equal the issuer published by OIDC_AUTHORITY (trailing slashes ignored).");

        var spaConsistent = true;
        if (!string.IsNullOrWhiteSpace(settings.SpaClientId) && !string.IsNullOrWhiteSpace(settings.SpaScope))
        {
            spaConsistent = string.IsNullOrWhiteSpace(settings.RequiredScope) ||
                            settings.SpaScope.EndsWith($"/{settings.RequiredScope}", StringComparison.OrdinalIgnoreCase);
        }

        Stage("spa_settings", spaConsistent,
            spaConsistent ? "consistent" : "scope_mismatch",
            "The SPA scope must end with the API's required delegated scope name.");

        if (!authorityValid || !issuerMatches)
        {
            return new DiagnosticReport("oidc", stages);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);

        JsonElement metadata;
        try
        {
            using var discovery = await client.GetAsync(
                $"{authority}/.well-known/openid-configuration", timeout.Token);
            if (discovery.StatusCode != HttpStatusCode.OK)
            {
                Stage("discovery", false, $"http_{(int)discovery.StatusCode}",
                    "Check the authority URL and network access to the tenant.");
                return new DiagnosticReport("oidc", stages);
            }

            await using var stream = await discovery.Content.ReadAsStreamAsync(timeout.Token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
            metadata = document.RootElement.Clone();
        }
        catch (OperationCanceledException)
        {
            Stage("discovery", false, "timeout", "The identity provider did not answer in time.");
            return new DiagnosticReport("oidc", stages);
        }
        catch (HttpRequestException)
        {
            Stage("discovery", false, "network_error", "Check DNS, connectivity, and TLS trust for the authority.");
            return new DiagnosticReport("oidc", stages);
        }
        catch (JsonException)
        {
            Stage("discovery", false, "malformed_metadata", "The discovery document is not valid JSON.");
            return new DiagnosticReport("oidc", stages);
        }

        var metadataIssuer = metadata.TryGetProperty("issuer", out var issuerElement) &&
                             issuerElement.ValueKind == JsonValueKind.String
            ? issuerElement.GetString()?.TrimEnd('/')
            : null;
        var publishedIssuerMatches = string.Equals(metadataIssuer, issuer, StringComparison.OrdinalIgnoreCase);
        var jwksUri = metadata.TryGetProperty("jwks_uri", out var jwksElement) &&
                      jwksElement.ValueKind == JsonValueKind.String
            ? jwksElement.GetString()
            : null;
        Stage("discovery", publishedIssuerMatches && !string.IsNullOrWhiteSpace(jwksUri),
            publishedIssuerMatches ? "issuer_matches" : "issuer_mismatch",
            "The provider's published issuer does not match OIDC_ISSUER.");
        if (string.IsNullOrWhiteSpace(jwksUri))
        {
            Stage("jwks", false, "jwks_uri_missing", "The discovery document lacks jwks_uri.");
            return new DiagnosticReport("oidc", stages);
        }

        try
        {
            using var jwks = await client.GetAsync(jwksUri, timeout.Token);
            if (jwks.StatusCode != HttpStatusCode.OK)
            {
                Stage("jwks", false, $"http_{(int)jwks.StatusCode}", "The JWKS endpoint did not answer 200.");
            }
            else
            {
                await using var stream = await jwks.Content.ReadAsStreamAsync(timeout.Token);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
                var keys = document.RootElement.TryGetProperty("keys", out var keysElement) &&
                           keysElement.ValueKind == JsonValueKind.Array
                    ? keysElement.EnumerateArray().Count(key =>
                        key.TryGetProperty("kid", out _) && key.TryGetProperty("kty", out _))
                    : 0;
                Stage("jwks", keys > 0, keys > 0 ? $"keys={keys}" : "no_usable_keys",
                    "The JWKS document has no keys with kid/kty.");
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or HttpRequestException or JsonException)
        {
            Stage("jwks", false, exception switch
            {
                OperationCanceledException => "timeout",
                JsonException => "malformed_jwks",
                _ => "network_error",
            }, "The JWKS endpoint could not be read.");
        }

        if (string.IsNullOrWhiteSpace(settings.SpaClientId) || string.IsNullOrWhiteSpace(settings.RedirectUri))
        {
            return new DiagnosticReport("oidc", stages);
        }

        var authorizeEndpoint = metadata.TryGetProperty("authorization_endpoint", out var authorizeElement) &&
                                authorizeElement.ValueKind == JsonValueKind.String
            ? authorizeElement.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(authorizeEndpoint))
        {
            Stage("authorize", false, "authorization_endpoint_missing",
                "The discovery document lacks authorization_endpoint.");
            return new DiagnosticReport("oidc", stages);
        }

        var authorizeUrl = new UriBuilder(authorizeEndpoint)
        {
            Query = string.Join("&", new[]
            {
                $"client_id={Uri.EscapeDataString(settings.SpaClientId)}",
                "response_type=code",
                $"redirect_uri={Uri.EscapeDataString(settings.RedirectUri)}",
                $"scope={Uri.EscapeDataString(settings.SpaScope ?? "openid")}",
                "prompt=none",
                "response_mode=query",
            }),
        }.Uri;
        try
        {
            using var response = await client.GetAsync(authorizeUrl, timeout.Token);
            var location = response.Headers.Location?.ToString() ?? "";
            var loginRequired = location.Contains("error=login_required", StringComparison.OrdinalIgnoreCase) ||
                                location.Contains("error=interaction_required", StringComparison.OrdinalIgnoreCase);
            Stage("authorize", loginRequired,
                loginRequired ? "login_required_expected"
                    : response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Found
                        or HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect
                        or HttpStatusCode.PermanentRedirect
                        ? "unexpected_redirect"
                        : $"unexpected_{(int)response.StatusCode}",
                "A noninteractive request should redirect with login_required; this proves only that the client/redirect/scope are recognized, never consent or token issuance.");
        }
        catch (Exception exception) when (exception is OperationCanceledException or HttpRequestException)
        {
            Stage("authorize", false,
                exception is OperationCanceledException ? "timeout" : "network_error", null);
        }

        return new DiagnosticReport("oidc", stages);
    }
}
