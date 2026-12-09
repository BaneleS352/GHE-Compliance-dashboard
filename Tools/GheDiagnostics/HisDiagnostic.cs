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
            catch (OperationCanceledException)
            {
                Stage("response", false, "timeout", "HIS did not finish returning a valid response within the bounded timeout.");
                return new DiagnosticReport("his", stages);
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

                if (records.Count == 0)
                {
                    Stage("response", false, "no_records", "HIS returned no records for this identifier.");
                    return new DiagnosticReport("his", stages);
                }

                if (records.Count > 1)
                {
                    Stage("response", false, $"ambiguous_records={records.Count}", "HIS returned multiple records for this identifier.");
                    return new DiagnosticReport("his", stages);
                }

                if (records[0].ValueKind != JsonValueKind.Object)
                {
                    Stage("response", false, "invalid_record_shape", "HIS data must contain an object record.");
                    return new DiagnosticReport("his", stages);
                }

                var record = records[0];
                var returnedCode = ReadText(record, "employeeCode");
                if (string.IsNullOrWhiteSpace(returnedCode) ||
                    !string.Equals(returnedCode.Trim(), employeeCode.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    Stage("response", false, "employee_identity_mismatch",
                        "HIS employeeCode must match the requested identifier; Node blocks profile sync on identity mismatch.");
                    return new DiagnosticReport("his", stages);
                }

                Stage("response", true,
                    $"records=1; fields={(fields.Count == 0 ? "none" : string.Join(",", fields.Take(40)))}");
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

    private static string? ReadText(JsonElement record, params string[] names)
    {
        foreach (var name in names)
        {
            if (!record.TryGetProperty(name, out var value))
                continue;

            if (value.ValueKind == JsonValueKind.String)
                return value.GetString()?.Trim();
            if (value.ValueKind == JsonValueKind.Number)
                return value.GetRawText();
        }

        return null;
    }
}
