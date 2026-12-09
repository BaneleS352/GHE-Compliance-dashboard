using System.Net;
using System.Text.Json;

namespace GheDiagnostics;

public sealed record HisProbeSettings(
    string BaseUrl,
    string? Token,
    IReadOnlyList<string> AllowedHosts,
    string TokenHeader = "Authorization",
    string TokenScheme = "Bearer");

/// <summary>
/// Read-only HIS inspection ported from the retired Node.js inspect-staff-api
/// command. It prints response shape and the complete response body so an
/// operator can inspect the configured HIS contract for an explicit lookup.
/// </summary>
public static class HisDiagnostic
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public static async Task<DiagnosticReport> RunAsync(
        HttpClient client, HisProbeSettings settings, string? employeeCode, CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, string> lookup = string.IsNullOrWhiteSpace(employeeCode)
            ? new Dictionary<string, string>()
            : new Dictionary<string, string>(StringComparer.Ordinal) { ["employeeId"] = employeeCode.Trim() };
        return await RunWithLookupsAsync(client, settings, lookup, cancellationToken);
    }

    public static async Task<DiagnosticReport> RunWithLookupsAsync(
        HttpClient client,
        HisProbeSettings settings,
        IReadOnlyDictionary<string, string> lookup,
        CancellationToken cancellationToken)
    {
        var stages = new List<DiagnosticStage>();
        void Stage(string name, bool passed, string code, string? hint = null, string? detail = null) =>
            stages.Add(new DiagnosticStage(name, passed, code, hint, detail));

        var urlValid = Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var baseUri) &&
                       baseUri.Scheme == Uri.UriSchemeHttps &&
                       baseUri.UserInfo.Length == 0;
        var allowListed = !urlValid ||
                          settings.AllowedHosts.Count == 0 ||
                          settings.AllowedHosts.Contains(baseUri!.Host, StringComparer.OrdinalIgnoreCase);
        Stage("configuration", urlValid && allowListed && lookup.Count > 0,
            !urlValid ? "invalid_endpoint"
                : !allowListed ? "host_not_allowed"
                : lookup.Count == 0 ? "lookup_required"
                : "valid",
            "Set HIS_BASE_URL to an HTTPS endpoint, list its host in HIS_ALLOWED_HOSTS, and pass a supported lookup option.");
        if (!urlValid || !allowListed || lookup.Count == 0)
        {
            return new DiagnosticReport("his", stages);
        }

        var endpoint = AddLookupParameters(baseUri!, lookup);

        var tokenHeader = string.IsNullOrWhiteSpace(settings.TokenHeader) ? "Authorization" : settings.TokenHeader.Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(tokenHeader, @"^[!#$%&'*+.^_`|~0-9A-Za-z-]+$"))
        {
            Stage("configuration", false, "invalid_token_header", "AUTH_TOKEN_HEADER must be a valid HTTP header name.");
            return new DiagnosticReport("his", stages);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Accept.ParseAdd("*/*");
        var token = settings.Token?.Trim();
        if (!string.IsNullOrWhiteSpace(token))
        {
            var scheme = settings.TokenScheme?.Trim() ?? "Bearer";
            var headerValue = System.Text.RegularExpressions.Regex.IsMatch(token, @"^\S+\s") || string.IsNullOrEmpty(scheme)
                ? token
                : $"{scheme} {token}";
            request.Headers.TryAddWithoutValidation(tokenHeader, headerValue);
        }

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (OperationCanceledException)
        {
            Stage("request", false, "timeout", "HIS did not answer within the bounded timeout.");
            return new DiagnosticReport("his", stages);
        }
        catch (HttpRequestException)
        {
            Stage("request", false, "network_error", "Check DNS, connectivity, and TLS trust for the HIS host.");
            return new DiagnosticReport("his", stages);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            var statusLine = $"HTTP {status} {response.ReasonPhrase}".TrimEnd();
            var requestCode = response.StatusCode switch
            {
                HttpStatusCode.OK => "ok",
                HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                    or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect => "redirect_rejected",
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "auth_rejected",
                HttpStatusCode.NotFound => "not_found",
                HttpStatusCode.TooManyRequests => "rate_limited",
                _ when status >= 500 => "server_error",
                _ => $"http_{status}",
            };
            var url = $"GET {endpoint.GetLeftPart(UriPartial.Path)}{endpoint.Query}";
            Stage("request", response.IsSuccessStatusCode, requestCode,
                response.IsSuccessStatusCode ? null : "HIS returned a non-success HTTP status.",
                $"{url}{Environment.NewLine}{statusLine}{Environment.NewLine}Authorization header: {(string.IsNullOrWhiteSpace(token) ? "not sent" : "included (value hidden)")}");

            string body;
            try
            {
                body = await response.Content.ReadAsStringAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                Stage("response", false, "timeout", "HIS did not finish returning the response body within the bounded timeout.");
                return new DiagnosticReport("his", stages);
            }
            var contentType = response.Content.Headers.ContentType?.ToString() ?? "not provided";
            if (string.IsNullOrWhiteSpace(body))
            {
                Stage("response", true, "empty_body", $"Content-Type: {contentType}{Environment.NewLine}Response body: (empty)");
                return new DiagnosticReport("his", stages);
            }

            try
            {
                using var document = JsonDocument.Parse(body);
                var shape = string.Join(Environment.NewLine, ResponseShape(document.RootElement));
                var json = JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions { WriteIndented = true });
                Stage("response", true, "json_body",
                    detail: $"Content-Type: {contentType}{Environment.NewLine}Response field paths and types:{Environment.NewLine}{Indent(shape)}{Environment.NewLine}Response JSON:{Environment.NewLine}{json}");
            }
            catch (JsonException)
            {
                Stage("response", true, "non_json_body", detail: $"Content-Type: {contentType}{Environment.NewLine}Response body:{Environment.NewLine}{body}");
            }
        }

        return new DiagnosticReport("his", stages);
    }

    private static Uri AddLookupParameters(Uri baseUri, IReadOnlyDictionary<string, string> lookup)
    {
        var builder = new UriBuilder(baseUri);
        var keys = lookup.Keys.ToHashSet(StringComparer.Ordinal);
        var query = builder.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(part =>
            {
                var rawKey = part.Split('=', 2)[0].Replace('+', ' ');
                var decodedKey = Uri.UnescapeDataString(rawKey);
                return !keys.Contains(decodedKey);
            })
            .ToList();
        query.AddRange(lookup.Select(pair =>
            $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
        builder.Query = string.Join('&', query);
        return builder.Uri;
    }

    private static IReadOnlyList<string> ResponseShape(JsonElement value, string path = "$", int depth = 0)
    {
        if (depth > 8)
            return [$"{path}: (depth limit)"];

        if (value.ValueKind == JsonValueKind.Array)
        {
            var items = value.EnumerateArray().ToList();
            if (items.Count == 0)
                return [$"{path}: array (empty)"];
            return [$"{path}: array ({items.Count} item{(items.Count == 1 ? "" : "s")})", .. ResponseShape(items[0], $"{path}[]", depth + 1)];
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            var properties = value.EnumerateObject().ToList();
            if (properties.Count == 0)
                return [$"{path}: object (empty)"];
            return properties.SelectMany(property => ResponseShape(property.Value, $"{path}.{property.Name}", depth + 1)).ToList();
        }

        var type = value.ValueKind switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.Number => "number",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Null => "null",
            _ => "unknown",
        };
        return [$"{path}: {type}"];
    }

    private static string Indent(string text) =>
        string.Join(Environment.NewLine, text.Split(Environment.NewLine).Select(line => $"  {line}"));
}
