using System.Net;
using System.Text.Json;
using Backend.Database;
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
/// - Optional HIS failures preserve the local profile; identity mismatches
///   and unsafe mapping/link conflicts block.
/// - HIS owns name, employee code, department, position, branch/organization,
///   employment status/type, termination date, and the resolved manager. The
///   application owns role, `isActive`, identity links, team membership,
///   workflow permissions, declarations, and approval history; the sync never
///   writes those.
/// </summary>
public sealed class StaffProfileSyncService(
    IHttpClientFactory httpClientFactory,
    Npgsql.NpgsqlDataSource dataSource,
    IConfiguration configuration,
    ILogger<StaffProfileSyncService>? logger = null)
{
    private const string GraphMeUrl = "https://graph.microsoft.com/v1.0/me";
    private static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Fixed outcome/reason vocabulary; never names, emails, codes,
    /// tokens, or upstream messages.</summary>
    private void LogOutcome(string outcome, string reason) =>
        logger?.LogInformation("Staff sync {Outcome} {Reason}", outcome, reason);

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

        var graphEmployeeId = await GetGraphEmployeeIdentifierAsync(
            validatedObjectId, graphToken, cancellationToken);
        if (graphEmployeeId is null)
        {
            LogOutcome("skipped", "graph_profile_unavailable");
            return;
        }

        var (record, upstreamSkipped) = await FetchStaffAsync(graphEmployeeId, cancellationToken);
        if (record is null)
        {
            // HIS enrichment is optional, but Graph's verified employeeId is
            // still the source for Team Member Code: persist it when the local
            // account exists so a later /me can retry the enrichment.
            if (upstreamSkipped)
            {
                await PersistEmployeeCodeOnlyAsync(localUserId, graphEmployeeId, cancellationToken);
            }

            LogOutcome("skipped", "his_not_found");
            return;
        }

        var staff = record.Value;
        var employeeCode = StaffField(staff, "employeeCode");
        if (string.IsNullOrEmpty(employeeCode) ||
            !string.Equals(employeeCode, graphEmployeeId, StringComparison.OrdinalIgnoreCase))
        {
            LogOutcome("blocked", "his_identity_mismatch");
            throw DomainException.Forbidden(
                "his_identity_mismatch", "HIS employee identity does not match the signed-in profile");
        }

        var name = StaffField(staff, "fullName", "fUllName");
        var email = ValidEmail(StaffField(staff, "email"));
        var departmentName = StaffField(staff, "departmentName");
        var position = StaffField(staff, "jobTitle");
        var branchName = StaffField(staff, "branchName");
        if (string.IsNullOrEmpty(name) || email is null || string.IsNullOrEmpty(departmentName) ||
            string.IsNullOrEmpty(position) || string.IsNullOrEmpty(branchName))
        {
            // Incomplete upstream data never blocks an otherwise verified login.
            await PersistEmployeeCodeOnlyAsync(localUserId, graphEmployeeId, cancellationToken);
            LogOutcome("skipped", "his_incomplete");
            return;
        }

        var organizationId = await ResolveOrganizationIdAsync(branchName, cancellationToken);
        if (organizationId is null)
        {
            await PersistEmployeeCodeOnlyAsync(localUserId, graphEmployeeId, cancellationToken);
            LogOutcome("skipped", "organization_unmapped");
            return;
        }

        var departmentId = await ResolveDepartmentIdAsync(
            departmentName, organizationId.Value, cancellationToken);
        if (departmentId is null)
        {
            await PersistEmployeeCodeOnlyAsync(localUserId, graphEmployeeId, cancellationToken);
            LogOutcome("skipped", "department_unresolved");
            return;
        }

        var managerCode = StaffField(staff, "managerEmployeeCode");
        var terminationDate = ParseTerminationDate(StaffField(staff, "terminationDate"));
        var employmentStatus = NullIfEmpty(StaffField(staff, "employmentStatus"));
        var employmentType = NullIfEmpty(StaffField(staff, "employmentType"));

        await ApplyProfileAsync(
            localUserId, employeeCode, name, email, departmentId.Value,
            position, organizationId.Value, branchName, employmentStatus, employmentType,
            terminationDate, managerCode, cancellationToken);
    }

    private async Task<string?> GetGraphEmployeeIdentifierAsync(
        string validatedObjectId, string graphToken, CancellationToken cancellationToken)
    {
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
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (!document.RootElement.TryGetProperty("id", out var objectIdElement) ||
                !string.Equals(objectIdElement.GetString(), validatedObjectId, StringComparison.OrdinalIgnoreCase))
            {
                throw DomainException.Forbidden(
                    "identity_mismatch", "Graph profile does not match the authenticated user");
            }

            return document.RootElement.TryGetProperty("employeeId", out var employeeIdElement) &&
                   employeeIdElement.ValueKind == JsonValueKind.String &&
                   !string.IsNullOrWhiteSpace(employeeIdElement.GetString())
                ? employeeIdElement.GetString()!.Trim()
                : null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (TaskCanceledException)
        {
            return null;
        }
        catch (JsonException)
        {
            // Malformed Graph payloads are optional-failure parity, not 500s.
            return null;
        }
    }

    /// <summary>Returns the single verified HIS record, or null with
    /// <paramref name="upstreamSkipped"/> set when the failure is optional
    /// (no match, transport, incomplete envelope).</summary>
    private async Task<(JsonElement? Record, bool UpstreamSkipped)> FetchStaffAsync(
        string employeeCode, CancellationToken cancellationToken)
    {
        var hisBaseUrl = configuration["HIS_BASE_URL"];
        if (string.IsNullOrWhiteSpace(hisBaseUrl) ||
            !Uri.TryCreate(hisBaseUrl, UriKind.Absolute, out var hisUri) ||
            hisUri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(hisUri.UserInfo) ||
            hisUri.Query.Length > 0 ||
            hisUri.Fragment.Length > 0)
        {
            return (null, false);
        }

        var hisAllowList = configuration["HIS_ALLOWED_HOSTS"]?
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (hisAllowList is { Count: > 0 } && !hisAllowList.Contains(hisUri.Host))
        {
            return (null, false);
        }

        // The documented UAT contract uses `employeeId`; some deployments expose
        // `employeeCode`. Both send only Graph's verified id.
        foreach (var parameter in new[] { "employeeId", "employeeCode" })
        {
            var outcome = await FetchStaffByAsync(hisUri, parameter, employeeCode, cancellationToken);
            if (outcome.Record is not null)
            {
                return (outcome.Record, false);
            }

            if (!outcome.Optional)
            {
                return (null, false);
            }
        }

        return (null, true);
    }

    private async Task<(JsonElement? Record, bool Optional)> FetchStaffByAsync(
        Uri hisUri, string queryParameter, string employeeCode, CancellationToken cancellationToken)
    {
        var hisToken = configuration["HIS_TOKEN"];
        try
        {
            var endpoint = new UriBuilder(hisUri)
            {
                Query = $"{queryParameter}={Uri.EscapeDataString(employeeCode)}",
            }.Uri;
            var his = httpClientFactory.CreateClient("HIS");
            his.Timeout = HttpTimeout;
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            if (!string.IsNullOrWhiteSpace(hisToken))
            {
                request.Headers.Authorization = new("Bearer", hisToken);
            }

            using var response = await his.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                // Redirects are errors (anti-SSRF boundary).
                return (null, false);
            }

            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest
                or HttpStatusCode.UnprocessableEntity)
            {
                return (null, true);
            }

            if (!response.IsSuccessStatusCode)
            {
                return (null, true);
            }

            JsonElement data;
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
                if (!document.RootElement.TryGetProperty("success", out var success) ||
                    success.ValueKind != JsonValueKind.True ||
                    !document.RootElement.TryGetProperty("data", out var parsedData))
                {
                    return (null, true);
                }

                data = parsedData.Clone();
            }
            catch (JsonException)
            {
                // Malformed upstream bodies are optional enrichment failures.
                return (null, true);
            }

            var records = data.ValueKind switch
            {
                JsonValueKind.Array => data.EnumerateArray().Select(element => element.Clone()).ToList(),
                JsonValueKind.Object => [data.Clone()],
                _ => [],
            };
            if (records.Count == 0)
            {
                return (null, true);
            }

            if (records.Count > 1)
            {
                throw DomainException.Forbidden(
                    "his_ambiguous_identity", "HIS returned more than one profile for the employee code");
            }

            return (records[0], false);
        }
        catch (HttpRequestException)
        {
            return (null, true);
        }
        catch (TaskCanceledException)
        {
            return (null, true);
        }
    }

    private async Task<long?> ResolveOrganizationIdAsync(string branchName, CancellationToken cancellationToken)
    {
        var raw = configuration["STAFF_BRANCH_ORG_MAP"];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string? shortCode = null;
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (string.Equals(property.Name.Trim(), branchName.Trim(), StringComparison.OrdinalIgnoreCase) &&
                        property.Value.ValueKind == JsonValueKind.String)
                    {
                        shortCode = property.Value.GetString();
                        break;
                    }
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(shortCode))
        {
            return null;
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """SELECT id FROM "Organization" WHERE lower("shortCode") = lower($1)""", connection);
        command.Parameters.AddWithValue(shortCode);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? null : Convert.ToInt64(value);
    }

    private async Task<long?> ResolveDepartmentIdAsync(
        string name, long organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await ResolveDepartmentIdAsync(connection, null, name, organizationId, cancellationToken);
    }

    private static async Task<long?> ResolveDepartmentIdAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string name, long organizationId, CancellationToken cancellationToken)
    {
        async Task<long?> SelectAsync()
        {
            await using var select = new NpgsqlCommand(
                """SELECT id FROM "Department" WHERE "organizationId" = $1 AND name = $2 LIMIT 1""",
                connection, transaction);
            select.Parameters.AddWithValue(organizationId);
            select.Parameters.AddWithValue(name);
            var value = await select.ExecuteScalarAsync(cancellationToken);
            return value is null or DBNull ? null : Convert.ToInt64(value);
        }

        var existing = await SelectAsync();
        if (existing is not null)
        {
            return existing;
        }

        await using (var create = new NpgsqlCommand(
            """
            INSERT INTO "Department" (name, "organizationId", "createdAt", "updatedAt")
            VALUES ($1, $2, now(), now())
            ON CONFLICT ("organizationId", name) DO NOTHING
            RETURNING id
            """, connection, transaction))
        {
            create.Parameters.AddWithValue(name);
            create.Parameters.AddWithValue(organizationId);
            var created = await create.ExecuteScalarAsync(cancellationToken);
            if (created is not null and not DBNull)
            {
                return Convert.ToInt64(created);
            }
        }

        return await SelectAsync();
    }

    private async Task<long?> ResolveManagerIdAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        string managerCode, long organizationId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(managerCode))
        {
            return null;
        }

        await using var command = new NpgsqlCommand(
            """
            SELECT id, "isActive" FROM "User"
            WHERE lower(trim("teamMemberNumber")) = lower($1) AND "organizationId" = $2
            LIMIT 2
            """, connection, transaction);
        command.Parameters.AddWithValue(managerCode.Trim());
        command.Parameters.AddWithValue(organizationId);
        var matches = new List<(long Id, bool Active)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                matches.Add((reader.GetInt64(0), reader.GetBoolean(1)));
            }
        }

        return matches.Count == 1 && matches[0].Active ? matches[0].Id : null;
    }

    private async Task PersistEmployeeCodeOnlyAsync(
        long localUserId, string graphEmployeeCode, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await using var update = new NpgsqlCommand(
                """
                UPDATE "User" SET "teamMemberNumber" = $1, "updatedAt" = now()
                WHERE id = $2 AND ("teamMemberNumber" = '' OR lower(trim("teamMemberNumber")) = lower($1))
                """, connection, transaction);
            update.Parameters.AddWithValue(graphEmployeeCode);
            update.Parameters.AddWithValue(localUserId);
            await update.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == "23505")
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw DomainException.Forbidden(
                "identity_mismatch", "Employee code is already linked to another account");
        }
    }

    private async Task ApplyProfileAsync(
        long localUserId, string employeeCode, string name, string email,
        long departmentId, string position, long organizationId, string branchName,
        string? employmentStatus, string? employmentType, DateTime? terminationDate,
        string managerCode, CancellationToken cancellationToken)
    {
        // All upstream I/O is finished: the write is one short transaction.
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        long? currentOrganization;
        long? currentManagerId;
        string currentTeamMemberNumber;
        await using (var load = new NpgsqlCommand(
            """
            SELECT "organizationId", "teamMemberNumber", "managerId"
            FROM "User" WHERE id = $1 FOR UPDATE
            """, connection, transaction))
        {
            load.Parameters.AddWithValue(localUserId);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                LogOutcome("skipped", "local_user_missing");
                return;
            }

            currentOrganization = reader.IsDBNull(0) ? null : reader.GetInt64(0);
            currentTeamMemberNumber = reader.GetString(1);
            currentManagerId = reader.IsDBNull(2) ? null : reader.GetInt64(2);
        }

        if (currentTeamMemberNumber.Length > 0 &&
            !string.Equals(currentTeamMemberNumber.Trim(), employeeCode.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            LogOutcome("blocked", "local_identity_mismatch");
            throw DomainException.Forbidden(
                "identity_mismatch", "HIS employee code does not match the linked account");
        }

        await using (var owner = new NpgsqlCommand(
            """SELECT id FROM "User" WHERE lower(email) = lower($1) AND id <> $2 LIMIT 1""",
            connection, transaction))
        {
            owner.Parameters.AddWithValue(email);
            owner.Parameters.AddWithValue(localUserId);
            if (await owner.ExecuteScalarAsync(cancellationToken) is long)
            {
                LogOutcome("blocked", "email_owned_by_another_account");
                throw DomainException.Forbidden(
                    "identity_mismatch", "HIS email is already linked to another account");
            }
        }

        // Manager ownership (legacy contract): a provided HIS manager code is
        // resolved safely; without one, an organization change clears the
        // link, otherwise the existing manager is preserved.
        long? managerId;
        if (!string.IsNullOrWhiteSpace(managerCode))
        {
            managerId = await ResolveManagerIdAsync(
                connection, transaction, managerCode, organizationId, cancellationToken);
        }
        else
        {
            managerId = currentOrganization != organizationId ? null : currentManagerId;
        }

        await using (var update = new NpgsqlCommand(
            """
            UPDATE "User" SET
                name = $1, email = $2, "teamMemberNumber" = $3, "departmentId" = $4,
                position = $5, "organizationId" = $6,
                "staffBranchCode" = $7, "staffEmploymentStatus" = $8, "staffEmploymentType" = $9,
                "staffTerminationDate" = $10, "staffProfileSyncedAt" = now(),
                "managerId" = $11, "updatedAt" = now()
            WHERE id = $12
            """, connection, transaction))
        {
            update.Parameters.AddWithValue(name);
            update.Parameters.AddWithValue(email);
            update.Parameters.AddWithValue(employeeCode);
            update.Parameters.AddWithValue(departmentId);
            update.Parameters.AddWithValue(position);
            update.Parameters.AddWithValue(organizationId);
            update.Parameters.AddWithValue(branchName);
            update.Parameters.AddWithValue(DbValue(employmentStatus));
            update.Parameters.AddWithValue(DbValue(employmentType));
            update.Parameters.AddWithValue(terminationDate is null ? DBNull.Value : terminationDate.Value);
            update.Parameters.AddWithValue(DbValue(managerId));
            update.Parameters.AddWithValue(localUserId);
            try
            {
                await update.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (PostgresException exception) when (exception.SqlState == "23505")
            {
                await transaction.RollbackAsync(CancellationToken.None);
                LogOutcome("blocked", "identity_conflict");
                throw DomainException.Forbidden(
                    "identity_mismatch", "HIS identity conflicts with an existing account");
            }
        }

        await transaction.CommitAsync(cancellationToken);
        LogOutcome("applied", "profile_synced");
    }

    private static string StaffField(JsonElement record, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (record.TryGetProperty(key, out var element))
            {
                var value = element.ValueKind switch
                {
                    JsonValueKind.String => element.GetString()?.Trim(),
                    JsonValueKind.Number => element.GetRawText(),
                    _ => null,
                };
                if (!string.IsNullOrEmpty(value))
                {
                    return value;
                }
            }
        }

        return "";
    }

    private static string? ValidEmail(string value)
    {
        var email = value.Trim().ToLowerInvariant();
        return email.Length > 0 && email.Contains('@') && email.Contains('.') ? email : null;
    }

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    private static DateTime? ParseTerminationDate(string value)
    {
        if (value.Length == 0 || value.StartsWith("0001-01-01", StringComparison.Ordinal))
        {
            return null;
        }

        return DateTime.TryParse(
            value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var parsed) ? parsed : null;
    }

    private static object DbValue<T>(T? value) where T : struct => value.HasValue ? value.Value : DBNull.Value;

    private static object DbValue(string? value) => value is null ? DBNull.Value : value;
}