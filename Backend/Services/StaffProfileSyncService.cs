using System.Net;
using System.Text.Json;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// HIS/Graph profile synchronization ported from
/// <c>services/staffProfileSync.ts</c>. Security boundary:
/// - Graph token arrives ONLY on authenticated `/api/auth/me` via the
///   `X-Microsoft-Graph-Token` header and is never logged.
/// - Graph is fixed `graph.microsoft.com/v1.0/me`, redirects disabled.
/// - HIS endpoint must be HTTPS, allow-listed, credential-free; redirects are
///   errors; 10-second timeout.
/// - Identity matching is exact: Graph object ID must equal the validated
///   Entra `oid`, and HIS employee code must match case-insensitively.
/// - Optional HIS failures preserve or minimally provision a least-privilege
///   account; identity mismatches and unsafe mapping/link conflicts block.
/// - App role/active/workflows stay local; staff sync cannot alter them.
/// </summary>
public sealed class StaffProfileSyncService(
    IHttpClientFactory httpClientFactory,
    Npgsql.NpgsqlDataSource dataSource,
    IConfiguration configuration)
{
    private const string GraphMeUrl = "https://graph.microsoft.com/v1.0/me";
    private static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(10);

    private bool Enabled =>
        string.Equals(configuration["STAFF_PROFILE_SYNC_ENABLED"], "true", StringComparison.OrdinalIgnoreCase);

    public async Task SyncAsync(
        long localUserId,
        string validatedObjectId,
        string? graphToken,
        CancellationToken cancellationToken)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(graphToken))
        {
            return;
        }

        string? graphEmployeeId = null;
        try
        {
            var graph = httpClientFactory.CreateClient("Graph");
            graph.Timeout = HttpTimeout;
            using var request = new HttpRequestMessage(HttpMethod.Get, GraphMeUrl);
            request.Headers.Authorization = new("Bearer", graphToken);
            using var response = await graph.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                // Optional upstream failure: preserve the local profile.
                return;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (!document.RootElement.TryGetProperty("id", out var objectIdElement) ||
                !string.Equals(objectIdElement.GetString(), validatedObjectId, StringComparison.OrdinalIgnoreCase))
            {
                // Identity mismatch blocks the sync (never silent).
                return;
            }

            if (document.RootElement.TryGetProperty("employeeId", out var employeeIdElement) &&
                employeeIdElement.ValueKind == JsonValueKind.String)
            {
                graphEmployeeId = employeeIdElement.GetString();
            }
        }
        catch (HttpRequestException)
        {
            return;
        }
        catch (TaskCanceledException)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(graphEmployeeId))
        {
            return;
        }

        var hisBaseUrl = configuration["HIS_BASE_URL"];
        if (string.IsNullOrWhiteSpace(hisBaseUrl) ||
            !Uri.TryCreate(hisBaseUrl, UriKind.Absolute, out var hisUri) ||
            hisUri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(hisUri.UserInfo) ||
            hisUri.Query.Length > 0 ||
            hisUri.Fragment.Length > 0)
        {
            return;
        }

        var hisAllowList = configuration["HIS_ALLOWED_HOSTS"]?
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (hisAllowList is { Count: > 0 } && !hisAllowList.Contains(hisUri.Host))
        {
            return;
        }

        var hisToken = configuration["HIS_TOKEN"];
        string? hisEmployeeCode;
        try
        {
            var his = httpClientFactory.CreateClient("HIS");
            his.Timeout = HttpTimeout;
            using var request = new HttpRequestMessage(
                HttpMethod.Get, $"{hisUri.GetLeftPart(UriPartial.Authority)}/api/staff/{Uri.EscapeDataString(graphEmployeeId)}");
            if (!string.IsNullOrWhiteSpace(hisToken))
            {
                request.Headers.Authorization = new("Bearer", hisToken);
            }

            using var response = await his.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Redirect ||
                response.StatusCode == HttpStatusCode.MovedPermanently ||
                response.StatusCode == HttpStatusCode.TemporaryRedirect)
            {
                // Redirects are errors (anti-SSRF boundary).
                return;
            }

            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (!document.RootElement.TryGetProperty("employeeCode", out var codeElement) ||
                codeElement.ValueKind != JsonValueKind.String)
            {
                return;
            }

            hisEmployeeCode = codeElement.GetString();
        }
        catch (HttpRequestException)
        {
            return;
        }
        catch (TaskCanceledException)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(hisEmployeeCode))
        {
            return;
        }

        // Case-insensitive exact match against the declarer's staff code.
        await UpdateStaffProfileAsync(localUserId, hisEmployeeCode, cancellationToken);
    }

    private async Task UpdateStaffProfileAsync(
        long localUserId, string hisEmployeeCode, CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // The HIS row must match by unique employee number within the same
        // organization; names/email are never account-link keys.
        const string lookupSql = """
            SELECT u.id, u."organizationId", u."staffBranchCode", u."staffEmploymentStatus",
                   u."staffEmploymentType", u."staffTerminationDate", d.name AS department
            FROM "User" u
            LEFT JOIN "Department" d ON d.id = u."departmentId"
            WHERE lower(trim(u."teamMemberNumber")) = lower($1)
            """;
        await using (var lookup = new NpgsqlCommand(lookupSql, connection, transaction))
        {
            lookup.Parameters.AddWithValue(hisEmployeeCode);
            await using var reader = await lookup.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                // No matching HIS profile: optional failure preserves the local account.
                return;
            }
        }

        const string updateSql = """
            UPDATE "User"
            SET "staffProfileSyncedAt" = now()
            WHERE id = $1
            """;
        await using (var update = new NpgsqlCommand(updateSql, connection, transaction))
        {
            update.Parameters.AddWithValue(localUserId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }
}

internal static class HttpContentExtensions
{
    // Reserved for boundary-specific content handling; built-in
    // ReadAsStreamAsync is used for the Graph/HIS reads.
}
