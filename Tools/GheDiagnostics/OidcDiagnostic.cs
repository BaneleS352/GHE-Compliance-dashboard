using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace GheDiagnostics;

public sealed record OidcProbeSettings(
    string Authority,
    string Issuer,
    string? Audience,
    string? AllowedClientIds,
    string? RequiredScope,
    string? SpaClientId,
    string? SpaAuthority,
    string? SpaScope,
    string? RedirectUri,
    string? SpaClientSecret,
    string? GraphAccessToken = null,
    bool DevelopmentMode = true,
    string? AppOrigin = null);

/// <summary>
/// Read-only OIDC preflight ported from the retired Node verifier. It validates
/// local configuration, discovery/JWKS reachability and a noninteractive
/// authorization response. It never redeems a code or prints tokens.
/// </summary>
public static partial class OidcDiagnostic
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public static async Task<DiagnosticReport> RunAsync(
        HttpClient client, OidcProbeSettings settings, CancellationToken cancellationToken)
    {
        var stages = new List<DiagnosticStage>();
        void Stage(string name, bool passed, string code, string? hint = null) =>
            stages.Add(new DiagnosticStage(name, passed, code, hint));

        var authority = ParseUrl(settings.Authority, settings.DevelopmentMode);
        Stage("authority", authority is not null,
            authority is null ? "invalid_or_missing" : "valid_https_or_loopback_http",
            "Set OIDC_AUTHORITY to a valid HTTPS URL (HTTP is allowed only for loopback in Development). ");
        var issuerValue = Usable(settings.Issuer) ? settings.Issuer.Trim() : settings.Authority.Trim();
        var issuer = ParseUrl(issuerValue, settings.DevelopmentMode);
        Stage("issuer", issuer is not null,
            issuer is null ? "invalid_or_missing" : "valid_https_or_loopback_http",
            "Set OIDC_ISSUER to a valid HTTPS URL (or use OIDC_AUTHORITY as its fallback).");

        var issuerMatches = authority is not null && issuer is not null &&
                            NormalizeIssuer(authority) == NormalizeIssuer(issuer);
        Stage("issuer_authority", issuerMatches,
            issuerMatches ? "matches" : "mismatch",
            "The OIDC issuer must match the authority, ignoring a trailing slash and the authority's /v2.0 suffix.");

        var audience = Usable(settings.Audience) ? settings.Audience!.Trim() : null;
        Stage("audience", audience is not null && !IsPlaceholder(audience),
            audience is not null && !IsPlaceholder(audience) ? "configured" : "missing_or_placeholder",
            "Configure OIDC_AUDIENCE with the API registration's expected audience.");

        var allowedClients = (settings.AllowedClientIds ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(Usable).ToArray();
        Stage("allowed_clients", allowedClients.Length > 0 &&
              allowedClients.All(clientId => !IsPlaceholder(clientId)),
            allowedClients.Length > 0 && allowedClients.All(clientId => !IsPlaceholder(clientId))
                ? $"configured={allowedClients.Length}" : "missing_or_placeholder",
            "Configure OIDC_ALLOWED_CLIENT_IDS with one or more valid client IDs.");

        var requiredScope = Usable(settings.RequiredScope) ? settings.RequiredScope!.Trim() : null;
        Stage("required_scope", requiredScope is not null &&
              RegexScopeName().IsMatch(requiredScope) && !IsPlaceholder(requiredScope),
            requiredScope is not null && RegexScopeName().IsMatch(requiredScope) && !IsPlaceholder(requiredScope)
                ? "configured" : "missing_or_invalid",
            "Configure OIDC_REQUIRED_SCOPE with the delegated scope name expected by the API.");

        var spaClient = Usable(settings.SpaClientId) ? settings.SpaClientId!.Trim() : null;
        Stage("spa_client", spaClient is not null && !IsPlaceholder(spaClient),
            spaClient is not null && !IsPlaceholder(spaClient) ? "configured" : "missing_or_placeholder",
            "Configure VITE_ENTRA_CLIENT_ID with the SPA application client ID.");

        var spaAuthorityValue = Usable(settings.SpaAuthority) ? settings.SpaAuthority! : settings.Authority;
        var spaAuthority = ParseUrl(spaAuthorityValue, settings.DevelopmentMode);
        Stage("spa_authority", spaAuthority is not null,
            spaAuthority is null ? "invalid_or_missing" : "valid_https_or_loopback_http",
            "Configure VITE_ENTRA_AUTHORITY; HTTP is allowed only for loopback in Development.");
        var authorityMatches = authority is not null && spaAuthority is not null &&
                              NormalizeAuthority(authority) == NormalizeAuthority(spaAuthority);
        Stage("authority_alignment", authorityMatches,
            authorityMatches ? "matches" : "mismatch",
            "Frontend and backend authorities must identify the same tenant/provider.");

        var spaScope = Usable(settings.SpaScope) ? settings.SpaScope!.Trim() : null;
        var scopeParts = ParseScope(spaScope);
        var scopeFormatValid = scopeParts is not null;
        Stage("spa_scope_format", scopeFormatValid,
            scopeFormatValid ? "valid_fully_qualified_scope" : "missing_or_invalid",
            "VITE_ENTRA_API_SCOPE must be a fully qualified api:// or https:// resource URI followed by a valid scope name.");
        var scopeMatches = scopeParts is not null && requiredScope is not null &&
                           scopeParts.Value.Name.Equals(requiredScope, StringComparison.Ordinal);
        Stage("scope_alignment", scopeMatches,
            scopeMatches ? "matches" : "mismatch",
            "The final name in VITE_ENTRA_API_SCOPE must equal OIDC_REQUIRED_SCOPE.");

        var spaAllowed = spaClient is not null && allowedClients.Contains(spaClient, StringComparer.OrdinalIgnoreCase);
        Stage("spa_client_allowlist", spaAllowed,
            spaAllowed ? "allowed" : "not_allowed_or_unconfigured",
            "The SPA client ID must appear in OIDC_ALLOWED_CLIENT_IDS.");

        if (scopeParts is not null && audience is not null)
        {
            var resource = scopeParts.Value.Resource;
            var apiUri = resource.StartsWith("api://", StringComparison.OrdinalIgnoreCase)
                ? resource[6..]
                : "";
            if (Guid.TryParse(apiUri, out var apiClientId))
            {
                var audienceMatches = Guid.TryParse(audience, out var expectedAudience) && apiClientId == expectedAudience;
                Stage("api_audience", audienceMatches,
                    audienceMatches ? "matches_scope_resource" : "mismatch",
                    "For a GUID api:// resource, OIDC_AUDIENCE should be that API registration's client ID for v2 tokens.");
            }
        }

        var redirect = ParseRedirect(settings.RedirectUri, settings.DevelopmentMode);
        Stage("redirect_uri", redirect is not null,
            redirect is not null ? "valid" : "invalid_or_missing",
            "Set VITE_ENTRA_REDIRECT_URI to a valid HTTPS URI (loopback HTTP is allowed in Development).");
        if (redirect is not null && settings.AppOrigin is not null)
        {
            var appOrigin = ParseRedirect(settings.AppOrigin, settings.DevelopmentMode);
            var originMatches = appOrigin is not null && redirect.GetLeftPart(UriPartial.Authority)
                .Equals(appOrigin.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
            Stage("redirect_origin", originMatches,
                originMatches ? "matches_app_origin" : "mismatch",
                "The configured redirect URI origin must match the running SPA origin.");
        }

        var hasSpaSecret = !string.IsNullOrWhiteSpace(settings.SpaClientSecret);
        Stage("spa_secret", !hasSpaSecret,
            hasSpaSecret ? "secret_found" : "not_configured",
            "Remove client secrets from frontend configuration; browser applications use PKCE.");

        var exposeApiResult = await VerifyExposeApiConfiguration(
            client, settings.GraphAccessToken, audience, scopeParts, cancellationToken);
        if (exposeApiResult is not null)
            stages.Add(exposeApiResult);

        var localConfigurationValid = authority is not null && issuer is not null && issuerMatches &&
                                      audience is not null && !IsPlaceholder(audience) && allowedClients.Length > 0 &&
                                      allowedClients.All(value => !IsPlaceholder(value)) && requiredScope is not null &&
                                      RegexScopeName().IsMatch(requiredScope) && !IsPlaceholder(requiredScope) &&
                                      spaClient is not null && !IsPlaceholder(spaClient) && spaAuthority is not null &&
                                      authorityMatches && scopeFormatValid && scopeMatches && spaAllowed &&
                                      redirect is not null && !hasSpaSecret;
        if (authority is null || issuer is null || !issuerMatches)
            return new DiagnosticReport("oidc", stages);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        JsonElement metadata;
        try
        {
            var discoveryUri = DiscoveryUri(authority);
            using var response = await client.GetAsync(discoveryUri, timeout.Token);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                Stage("discovery", false, $"http_{(int)response.StatusCode}", "Check provider URL and network/TLS access.");
                return new DiagnosticReport("oidc", stages);
            }
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
            metadata = document.RootElement.Clone();
        }
        catch (OperationCanceledException)
        {
            Stage("discovery", false, "timeout", "The identity provider did not answer within the bounded timeout.");
            return new DiagnosticReport("oidc", stages);
        }
        catch (HttpRequestException)
        {
            Stage("discovery", false, "network_error", "Check DNS, connectivity, and TLS trust for the authority.");
            return new DiagnosticReport("oidc", stages);
        }
        catch (JsonException)
        {
            Stage("discovery", false, "malformed_metadata", "Discovery metadata is not valid JSON.");
            return new DiagnosticReport("oidc", stages);
        }

        var metadataIssuer = GetString(metadata, "issuer");
        var publishedIssuerMatches = metadataIssuer is not null &&
                                    NormalizeIssuerValue(metadataIssuer) == NormalizeIssuer(issuer);
        var jwksUriValue = GetString(metadata, "jwks_uri");
        var jwksUri = ParseUrl(jwksUriValue, settings.DevelopmentMode);
        Stage("discovery", publishedIssuerMatches && jwksUri is not null,
            !publishedIssuerMatches ? "issuer_mismatch" : jwksUri is null ? "jwks_uri_invalid" : "issuer_matches",
            "Discovery issuer must match OIDC_ISSUER and jwks_uri must use HTTPS (loopback HTTP only in Development).");
        if (jwksUri is null)
            return new DiagnosticReport("oidc", stages);

        try
        {
            using var jwks = await client.GetAsync(jwksUri, timeout.Token);
            if (jwks.StatusCode != HttpStatusCode.OK)
            {
                Stage("jwks", false, $"http_{(int)jwks.StatusCode}", "The JWKS endpoint did not answer HTTP 200.");
            }
            else
            {
                await using var stream = await jwks.Content.ReadAsStreamAsync(timeout.Token);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
                var keys = document.RootElement.TryGetProperty("keys", out var keysElement) &&
                           keysElement.ValueKind == JsonValueKind.Array
                    ? keysElement.EnumerateArray().Count(key =>
                        GetString(key, "kid") is not null && GetString(key, "kty") is not null)
                    : 0;
                Stage("jwks", keys > 0, keys > 0 ? $"keys={keys}" : "no_usable_keys",
                    "JWKS must contain at least one key with kid and kty.");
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

        if (!localConfigurationValid || spaClient is null || spaScope is null || redirect is null || spaAuthority is null)
            return new DiagnosticReport("oidc", stages);

        var authorizeEndpoint = ParseUrl(GetString(metadata, "authorization_endpoint"), settings.DevelopmentMode);
        if (authorizeEndpoint is null)
        {
            Stage("authorize", false, "authorization_endpoint_invalid", "Discovery did not publish a valid authorization endpoint.");
            return new DiagnosticReport("oidc", stages);
        }

        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier)));
        var authorize = new UriBuilder(authorizeEndpoint)
        {
                Query = FormEncoding(new Dictionary<string, string>
            {
                ["client_id"] = spaClient,
                ["response_type"] = "code",
                ["response_mode"] = "query",
                ["redirect_uri"] = redirect.ToString(),
                ["scope"] = $"openid profile email {spaScope}",
                ["state"] = Guid.NewGuid().ToString("N"),
                ["nonce"] = Guid.NewGuid().ToString("N"),
                ["code_challenge"] = challenge,
                ["code_challenge_method"] = "S256",
                ["prompt"] = "none",
                }),
        }.Uri;

        try
        {
            using var response = await client.GetAsync(authorize, timeout.Token);
            var location = response.Headers.Location;
            Uri? callback = null;
            if (location is not null)
                callback = location.IsAbsoluteUri ? location : new Uri(authorizeEndpoint, location);

            var callbackError = callback is not null ? QueryValue(callback, "error") : null;
            var callbackCodePresent = callback is not null && QueryValue(callback, "code") is not null;
            var errorDescription = callback is not null ? QueryValue(callback, "error_description") : null;
            var aadsts = FindAadsts(errorDescription);
            var authFailure = AuthorizationFailure(callbackError, aadsts);
            if (authFailure is not null)
            {
                Stage("authorize", false, authFailure, "Review the client, API scope, redirect registration, and consent configuration.");
            }
            else if (callback is null)
            {
                Stage("authorize", false, $"unexpected_http_{(int)response.StatusCode}", "The provider did not return an authorization callback.");
            }
            else
            {
                var callbackMatches = callback.GetLeftPart(UriPartial.Authority).Equals(
                                          redirect.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase) &&
                                      callback.AbsolutePath.Equals(redirect.AbsolutePath, StringComparison.OrdinalIgnoreCase);
                if (!callbackMatches)
                    Stage("authorize", false, "unexpected_callback", "The authorization response did not return to the configured SPA redirect URI.");
                else if ((callbackError is "login_required" or "user_authentication_required") || aadsts == "AADSTS50058")
                    Stage("authorize", true, "login_required_expected", "Expected noninteractive result; this does not prove consent or token issuance.");
                else if (callbackCodePresent)
                    Stage("authorize", true, "authorization_accepted_code_not_redeemed", "A code was returned and deliberately not read or redeemed.");
                else
                    Stage("authorize", false, "unexpected_authorize_response", "The callback did not contain an expected no-session error or authorization code.");
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or HttpRequestException)
        {
            Stage("authorize", false, exception is OperationCanceledException ? "timeout" : "network_error", null);
        }

        return new DiagnosticReport("oidc", stages);
    }

    private static async Task<DiagnosticStage?> VerifyExposeApiConfiguration(
        HttpClient client, string? graphToken, string? audience,
        (string Resource, string Name)? scope, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(graphToken))
            return new DiagnosticStage("entra_api_registration", true, "skipped_no_graph_token",
                "Set ENTRA_GRAPH_ACCESS_TOKEN to inspect the API registration through Microsoft Graph.");
        if (audience is null || scope is null)
            return new DiagnosticStage("entra_api_registration", false, "configuration_required",
                "Audience and API scope must be valid before Graph registration inspection.");
        try
        {
            var filter = Uri.EscapeDataString($"appId eq '{audience.Replace("'", "''", StringComparison.Ordinal)}'");
            using var response = await client.GetAsync(
                $"https://graph.microsoft.com/v1.0/applications?$filter={filter}&$select=appId,identifierUris,api",
                cancellationToken);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return new DiagnosticStage("entra_api_registration", false, "graph_authorization_failed",
                    "Use a short-lived Graph token with Application.Read.All and required admin consent.");
            if (!response.IsSuccessStatusCode)
                return new DiagnosticStage("entra_api_registration", false, $"graph_http_{(int)response.StatusCode}");

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var application = document.RootElement.TryGetProperty("value", out var values) &&
                              values.ValueKind == JsonValueKind.Array
                ? values.EnumerateArray().FirstOrDefault(item =>
                    GetString(item, "appId")?.Equals(audience, StringComparison.OrdinalIgnoreCase) == true)
                : default;
            if (application.ValueKind != JsonValueKind.Object)
                return new DiagnosticStage("entra_api_registration", false, "application_not_found");

            var requestedV2 = application.TryGetProperty("api", out var api) &&
                              api.TryGetProperty("requestedAccessTokenVersion", out var version) &&
                              version.ValueKind == JsonValueKind.Number && version.GetInt32() == 2;
            var identifierMatches = application.TryGetProperty("identifierUris", out var identifiers) &&
                                    identifiers.ValueKind == JsonValueKind.Array && identifiers.EnumerateArray()
                                        .Any(item => item.ValueKind == JsonValueKind.String &&
                                            NormalizeResource(item.GetString() ?? "") == NormalizeResource(scope.Value.Resource));
            var enabledScope = api.ValueKind == JsonValueKind.Object &&
                               api.TryGetProperty("oauth2PermissionScopes", out var scopes) &&
                               scopes.ValueKind == JsonValueKind.Array && scopes.EnumerateArray().Any(item =>
                                   GetString(item, "value") == scope.Value.Name &&
                                   item.TryGetProperty("isEnabled", out var enabled) && enabled.ValueKind == JsonValueKind.True);
            return new DiagnosticStage("entra_api_registration", requestedV2 && identifierMatches && enabledScope,
                requestedV2 && identifierMatches && enabledScope ? "matches" : "registration_mismatch",
                "Graph inspection checks v2 token version, Application ID URI, and enabled delegated scope.");
        }
        catch (Exception exception) when (exception is OperationCanceledException or HttpRequestException or JsonException)
        {
            return new DiagnosticStage("entra_api_registration", false,
                exception is OperationCanceledException ? "timeout" : "inspection_failed",
                "Microsoft Graph registration inspection failed; response details are suppressed.");
        }
    }

    private static string? AuthorizationFailure(string? error, string? aadsts)
    {
        if (aadsts == "AADSTS500011" || error == "invalid_resource") return "api_resource_not_found";
        if (aadsts is "AADSTS50011" or "AADSTS500113") return "redirect_uri_rejected";
        if (aadsts == "AADSTS700016") return "spa_application_not_found";
        if (aadsts == "AADSTS50058") return null;
        if (error == "consent_required") return "consent_required";
        if (error == "interaction_required") return "interaction_required";
        if (error is not null && error is not ("login_required" or "user_authentication_required"))
            return $"provider_error_{SanitizeCode(error)}";
        return null;
    }

    private static Uri? ParseUrl(string? value, bool developmentMode)
    {
        if (!Usable(value) || !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            return null;
        return uri.Scheme == Uri.UriSchemeHttps ||
               (developmentMode && uri.IsLoopback) ? uri : null;
    }

    private static Uri? ParseRedirect(string? value, bool developmentMode)
    {
        var uri = ParseUrl(value, developmentMode);
        return uri is not null && uri.AbsolutePath.Length > 0 ? uri : null;
    }

    private static Uri DiscoveryUri(Uri authority)
    {
        var builder = new UriBuilder(authority);
        var path = builder.Path.TrimEnd('/');
        if (!path.EndsWith("/v2.0", StringComparison.OrdinalIgnoreCase)) path += "/v2.0";
        builder.Path = path + "/.well-known/openid-configuration";
        return builder.Uri;
    }

    private static string NormalizeAuthority(Uri uri)
    {
        var normalized = NormalizeIssuerValue(uri.ToString());
        return normalized.EndsWith("/v2.0", StringComparison.OrdinalIgnoreCase)
            ? normalized[..^5]
            : normalized;
    }
    private static string NormalizeIssuer(Uri uri) => NormalizeIssuerValue(uri.ToString());
    private static string NormalizeIssuerValue(string value) => value.Trim().TrimEnd('/').ToLowerInvariant();
    private static string NormalizeResource(string value) => value.Trim().TrimEnd('/').ToLowerInvariant();

    private static (string Resource, string Name)? ParseScope(string? scope)
    {
        if (!Usable(scope)) return null;
        var value = scope!.Trim();
        var separator = value.LastIndexOf('/');
        if (separator <= 0 || separator == value.Length - 1) return null;

        var resource = value[..separator];
        var name = value[(separator + 1)..];
        if (!RegexScopeName().IsMatch(name)) return null;

        var validResource = System.Text.RegularExpressions.Regex.IsMatch(
                                resource, @"^api://[^/\s?#]+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ||
                            System.Text.RegularExpressions.Regex.IsMatch(
                                resource, @"^https://[^\s?#]+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return validResource ? (resource, name) : null;
    }

    internal static (string Resource, string Name)? ParseScopeForTest(string? scope) => ParseScope(scope);

    private static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? QueryValue(Uri uri, string key)
    {
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (var item in query)
        {
            var pair = item.Split('=', 2);
            if (Uri.UnescapeDataString(pair[0].Replace('+', ' ')).Equals(key, StringComparison.OrdinalIgnoreCase))
                return pair.Length == 2 ? Uri.UnescapeDataString(pair[1].Replace('+', ' ')) : "";
        }
        return null;
    }

    private static string? FindAadsts(string? value)
    {
        if (value is null) return null;
        var match = System.Text.RegularExpressions.Regex.Match(value, @"\bAADSTS\d{5,}\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? match.Value.ToUpperInvariant() : null;
    }

    private static string SanitizeCode(string value) =>
        new(value.ToLowerInvariant().Where(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-').Take(64).ToArray());

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string FormEncoding(IReadOnlyDictionary<string, string> values) =>
        string.Join('&', values.Select(pair =>
            $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));

    private static bool Usable(string? value) => !string.IsNullOrWhiteSpace(value) && !IsPlaceholder(value);

    private static bool IsPlaceholder(string value) =>
        System.Text.RegularExpressions.Regex.IsMatch(value.Trim(), @"<[^>]+>|replace[-_ ]?with|your[-_ ]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z0-9._-]+$")]
    private static partial System.Text.RegularExpressions.Regex RegexScopeName();
}
