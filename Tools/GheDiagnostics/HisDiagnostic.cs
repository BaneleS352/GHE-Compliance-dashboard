using System.Net;
using System.Text.Json;

namespace GheDiagnostics;

public sealed record HisProbeSettings(string BaseUrl, string? Token, IReadOnlyList<string> AllowedHosts);

/// <summary>
/// Read-only HIS preflight: validates the configured HTTPS/allow-listed
/// endpoint, performs one bounded lookup for an explicitly supplied employee
/// identifier, and reports status, result count, and field names/types.
/// Employee identifiers, names, email addresses, tokens, and payload values
/// are never printed.
/// </summary>
public static class HisDiagnostic
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static async Task<DiagnosticReport> RunAsync(
        HttpClient client, HisProbeSettings settings, string? employeeCode, CancellationToken cancellationToken)
    {
        var stages = new List<DiagnosticStage>();
        void Stage(string name, bool passed, string code, string? hint = null) =>
            stages.Add(new DiagnosticStage(name, passed, code, hint));

        var urlValid = Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var baseUri) &&
                       baseUri.Scheme == Uri.UriSchemeHttps &&
                       baseUri.UserInfo.Length == 0 &&
                       baseUri.Query.Length == 0 &&
                       baseUri.Fragment.Length == 0;
        var allowListed = !urlValid ||
                          settings.AllowedHosts.Count == 0 ||
                          settings.AllowedHosts.Contains(baseUri!.Host, StringComparer.OrdinalIgnoreCase);
        Stage("configuration", urlValid && allowListed && !string.IsNullOrWhiteSpace(employeeCode),
            !urlValid ? "invalid_endpoint"
                : !allowListed ? "host_not_allowed"
                : string.IsNullOrWhiteSpace(employeeCode) ? "employee_identifier_required"
                : "valid",
            "Set HIS_BASE_URL to an HTTPS endpoint, list its host in HIS_ALLOWED_HOSTS, and pass --employee <code>.");
        if (!urlValid || !allowListed || string.IsNullOrWhiteSpace(employeeCode))
        {
            return new DiagnosticReport("his", stages);
        }

        var endpoint = new UriBuilder(baseUri!)
        {
            Query = $"employeeId={Uri.EscapeDataString(employeeCode.Trim())}",
        }.Uri;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Accept.ParseAdd("application/json");
        if (!string.IsNullOrWhiteSpace(settings.Token))
        {
            request.Headers.Authorization = new("Bearer", settings.Token);
        }

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, timeout.Token);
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
            var code = response.StatusCode switch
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
            Stage("request", response.StatusCode == HttpStatusCode.OK, code,
                response.StatusCode == HttpStatusCode.OK
                    ? null
                    : "HIS must answer 200 over HTTPS without redirects; check credentials and the endpoint contract.");
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return new DiagnosticReport("his", stages);
            }

            JsonDocument document;
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
            }
            catch (JsonException)
            {
                Stage("response", false, "malformed_json", "HIS returned a body that is not JSON.");
                return new DiagnosticReport("his", stages);
            }

            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("success", out var success) ||
                    success.ValueKind != JsonValueKind.True)
                {
                    Stage("response", false, "unsuccessful_envelope", "HIS reported success != true for this identifier.");
                    return new DiagnosticReport("his", stages);
                }

                var records = root.TryGetProperty("data", out var data)
                    ? data.ValueKind switch
                    {
                        JsonValueKind.Array => data.EnumerateArray().ToList(),
                        JsonValueKind.Object => [data],
                        _ => [],
                    }
                    : [];
                var fields = records
                    .Where(record => record.ValueKind == JsonValueKind.Object)
                    .SelectMany(record => record.EnumerateObject())
                    .Select(property => $"{property.Name}:{TypeName(property.Value.ValueKind)}")
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(field => field, StringComparer.Ordinal)
                    .ToList();
                Stage("response", records.Count > 0,
                    records.Count == 0
                        ? "no_records"
                        : $"records={records.Count}; fields={(fields.Count == 0 ? "none" : string.Join(",", fields.Take(40)))}",
                    "HIS returned no records for this identifier.");
            }
        }

        return new DiagnosticReport("his", stages);
    }

    private static string TypeName(JsonValueKind kind) => kind switch
    {
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Array => "array",
        JsonValueKind.Object => "object",
        JsonValueKind.Null => "null",
        _ => "unknown",
    };
}
