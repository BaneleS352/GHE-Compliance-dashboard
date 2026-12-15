using System.Net;
using Backend.Configuration;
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
///   and unsafe profile-link conflicts block.
/// - HIS owns name, employee code, department, position, company/organization,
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
    // employeeId is not included in Graph's default /me property set.
    private const string GraphMeUrl = "https://graph.microsoft.com/v1.0/me?$select=id,employeeId";
    private static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Fixed outcome/reason vocabulary; never names, emails, codes,
    /// tokens, or upstream messages.</summary>
    private void LogOutcome(string outcome, string reason) =>
        logger?.LogInformation("Staff sync {Outcome} {Reason}", outcome, reason);

    public async Task SyncAsync(
        long localUserId,
        string validatedObjectId,
        string? graphToken,
        CancellationToken cancellationToken)
    {
        if (IsLoopbackTestIssuer)
        {
            return;
        }

        var graphEmployeeId = string.IsNullOrWhiteSpace(graphToken)
            ? await FindStoredEmployeeCodeAsync(localUserId, cancellationToken)
            : await GetGraphEmployeeIdentifierAsync(validatedObjectId, graphToken, cancellationToken);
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
        var companyName = StaffField(staff, "companyName");
        var branchName = StaffField(staff, "branchName");
        if (string.IsNullOrEmpty(name) || email is null || string.IsNullOrEmpty(departmentName) ||
            string.IsNullOrEmpty(position) || string.IsNullOrEmpty(companyName) || string.IsNullOrEmpty(branchName))
        {
            // Incomplete upstream data never blocks an otherwise verified login.
            await PersistEmployeeCodeOnlyAsync(localUserId, graphEmployeeId, cancellationToken);
            LogOutcome("skipped", "his_incomplete");
            return;
        }

        var organizationId = await ResolveOrganizationIdAsync(companyName, cancellationToken);

        var departmentId = await ResolveDepartmentIdAsync(
            departmentName, organizationId, cancellationToken);
        if (departmentId is null)
        {
            await PersistEmployeeCodeOnlyAsync(localUserId, graphEmployeeId, cancellationToken);
            LogOutcome("skipped", "department_unresolved");
            return;
        }

        // GHE approval is assigned to the SalaryManager. Prefer the explicit
        // employee code because it is the HIS staff-search key; keep the entity
        // code only as a fallback for older HIS responses.
        var managerCode = StaffField(staff,
            "salaryManagerEmployeeCode", "salaryManagerEmployeeId", "salaryManagerEntityCode");
        var terminationDate = ParseTerminationDate(StaffField(staff, "terminationDate"));
        var employmentStatus = NullIfEmpty(StaffField(staff, "employmentStatus"));
        var employmentType = NullIfEmpty(StaffField(staff, "employmentType"));

        // All upstream I/O (including manager provisioning) finishes before
        // the short profile-write transaction.
        var managerId = await ResolveOrProvisionManagerAsync(managerCode, organizationId, cancellationToken);

        await ApplyProfileAsync(
            localUserId, employeeCode, name, email, departmentId.Value,
            position, organizationId, branchName, employmentStatus, employmentType,
            terminationDate, managerCode, managerId, cancellationToken);
    }

    private async Task<string?> FindStoredEmployeeCodeAsync(
        long localUserId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT NULLIF(btrim(\"teamMemberNumber\"), '') FROM \"User\" WHERE id = $1", connection);
        command.Parameters.AddWithValue(localUserId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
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
        var hisBaseUrl = configuration[AppSettings.HisBaseUrl];
        if (string.IsNullOrWhiteSpace(hisBaseUrl) ||
            !Uri.TryCreate(hisBaseUrl, UriKind.Absolute, out var hisUri) ||
            hisUri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(hisUri.UserInfo) ||
            hisUri.Query.Length > 0 ||
            hisUri.Fragment.Length > 0)
        {
            return (null, false);
        }

        var hisAllowList = configuration[AppSettings.HisAllowedHosts]?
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
        var hisToken = configuration[AppSettings.HisToken];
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

    private async Task<long> ResolveOrganizationIdAsync(string companyName, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await HisOrganizationService.ResolveOrCreateAsync(
            connection, null, companyName, cancellationToken);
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

    /// <summary>
    /// Manager resolution (legacy protocol): a unique active local match wins;
    /// otherwise the manager's own verified HIS record provisions or updates a
    /// least-privilege approver account in the same organization. Never
    /// inferred from a display name, and any ambiguity or upstream failure
    /// resolves to no manager link (the profile itself still syncs).
    /// </summary>
    private async Task<long?> ResolveOrProvisionManagerAsync(
        string managerCode, long organizationId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(managerCode))
        {
            return null;
        }

        var matches = await ReadManagerMatchesAsync(managerCode.Trim(), organizationId, cancellationToken);
        if (matches.Count > 1)
        {
            return null;
        }

        if (matches.Count == 1)
        {
            return matches[0].Active ? matches[0].Id : null;
        }

        var (record, _) = await FetchStaffAsync(managerCode.Trim(), cancellationToken);
        if (record is null)
        {
            return null;
        }

        var staff = record.Value;
        if (!string.Equals(StaffField(staff, "employeeCode"), managerCode.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var name = StaffField(staff, "fullName", "fUllName");
        var email = ValidEmail(StaffField(staff, "email"));
        var departmentName = StaffField(staff, "departmentName");
        var position = StaffField(staff, "jobTitle");
        var companyName = StaffField(staff, "companyName");
        var branchName = StaffField(staff, "branchName");
        if (string.IsNullOrEmpty(name) || email is null || string.IsNullOrEmpty(departmentName) ||
            string.IsNullOrEmpty(position) || string.IsNullOrEmpty(companyName) || string.IsNullOrEmpty(branchName))
        {
            return null;
        }

        var managerOrganization = await ResolveOrganizationIdAsync(companyName, cancellationToken);
        if (managerOrganization != organizationId)
        {
            // Workflow assignment stays inside one organization.
            return null;
        }

        var departmentId = await ResolveDepartmentIdAsync(departmentName, organizationId, cancellationToken);
        if (departmentId is null)
        {
            return null;
        }

        return await UpsertManagerAccountAsync(
            managerCode.Trim(), name, email, departmentId.Value, position,
            organizationId, branchName, cancellationToken);
    }

    private async Task<List<(long Id, bool Active)>> ReadManagerMatchesAsync(
        string managerCode, long organizationId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await ReadManagerMatchesAsync(connection, null, managerCode, organizationId, cancellationToken);
    }

    private static async Task<List<(long Id, bool Active)>> ReadManagerMatchesAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string managerCode, long organizationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT id, "isActive" FROM "User"
            WHERE lower(trim("teamMemberNumber")) = lower($1) AND "organizationId" = $2
            LIMIT 2
            """, connection, transaction);
        command.Parameters.AddWithValue(managerCode);
        command.Parameters.AddWithValue(organizationId);
        var matches = new List<(long Id, bool Active)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            matches.Add((reader.GetInt64(0), reader.GetBoolean(1)));
        }

        return matches;
    }

    private static async Task<List<(long Id, bool Active)>> ReadEmployeeMatchesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        string employeeCode, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT id, "isActive" FROM "User"
            WHERE lower(trim("teamMemberNumber")) = lower($1)
            LIMIT 2
            """, connection, transaction);
        command.Parameters.AddWithValue(employeeCode);
        var matches = new List<(long Id, bool Active)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            matches.Add((reader.GetInt64(0), reader.GetBoolean(1)));
        }

        return matches;
    }

    private async Task<long?> UpsertManagerAccountAsync(
        string managerCode, string name, string email, long departmentId, string position,
        long organizationId, string branchName, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // A prior branch-based organization assignment may have left this HIS
        // employee in an old organization. The manager's record has already
        // been verified against HIS companyName before we get here, so reconcile
        // the unique employee-code match globally instead of leaving the
        // declarer's managerId empty because the manager email is already used.
        var matches = await ReadEmployeeMatchesAsync(
            connection, transaction, managerCode, cancellationToken);
        if (matches.Count > 1)
        {
            return null;
        }

        long? targetId = matches.Count == 1 ? matches[0].Id : null;
        if (matches.Count == 1 && !matches[0].Active)
        {
            // Never reactivate a disabled account from HIS data.
            return null;
        }

        await using (var owner = new NpgsqlCommand(
            """SELECT id FROM "User" WHERE lower(email) = lower($1) AND id <> $2 LIMIT 1""",
            connection, transaction))
        {
            owner.Parameters.AddWithValue(email);
            owner.Parameters.AddWithValue(targetId ?? 0L);
            if (await owner.ExecuteScalarAsync(cancellationToken) is long)
            {
                return null;
            }
        }

        if (targetId is not null)
        {
            // The organization guard applies to manager links. When moving a
            // stale manager profile, clear links from users in its old
            // organization and its own possibly stale manager link first.
            await using (var detach = new NpgsqlCommand(
                "UPDATE \"User\" SET \"managerId\" = NULL, \"updatedAt\" = now() WHERE \"managerId\" = $1 AND \"organizationId\" IS DISTINCT FROM $2",
                connection, transaction))
            {
                detach.Parameters.AddWithValue(targetId.Value);
                detach.Parameters.AddWithValue(organizationId);
                await detach.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var update = new NpgsqlCommand(
                """
                UPDATE "User" SET
                    name = $1, email = $2, "departmentId" = $3, position = $4, "organizationId" = $5,
                    "staffBranchCode" = $6,
                    "managerId" = CASE WHEN "organizationId" IS DISTINCT FROM $5 THEN NULL ELSE "managerId" END,
                    "updatedAt" = now(),
                    role = CASE WHEN role = 'admin' THEN role ELSE 'approver' END
                WHERE id = $7
                """, connection, transaction);
            update.Parameters.AddWithValue(name);
            update.Parameters.AddWithValue(email);
            update.Parameters.AddWithValue(departmentId);
            update.Parameters.AddWithValue(position);
            update.Parameters.AddWithValue(organizationId);
            update.Parameters.AddWithValue(branchName);
            update.Parameters.AddWithValue(targetId.Value);
            await update.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            LogOutcome("applied", "manager_updated");
            return targetId;
        }

        long? createdId = null;
        try
        {
            await using var create = new NpgsqlCommand(
                """
                INSERT INTO "User"
                    (name, email, role, "isActive", "teamMemberNumber", position,
                     "organizationId", "departmentId", "staffBranchCode", "updatedAt")
                VALUES ($1, $2, 'approver', true, $3, $4, $5, $6, $7, now())
                RETURNING id
                """, connection, transaction);
            create.Parameters.AddWithValue(name);
            create.Parameters.AddWithValue(email);
            create.Parameters.AddWithValue(managerCode);
            create.Parameters.AddWithValue(position);
            create.Parameters.AddWithValue(organizationId);
            create.Parameters.AddWithValue(departmentId);
            create.Parameters.AddWithValue(branchName);
            createdId = Convert.ToInt64(await create.ExecuteScalarAsync(cancellationToken));
        }
        catch (PostgresException exception) when (exception.SqlState == "23505")
        {
            // Concurrent provisioning: reload the unique winner below.
            createdId = null;
        }

        await transaction.CommitAsync(cancellationToken);
        if (createdId is null)
        {
            var raced = await ReadManagerMatchesAsync(managerCode, organizationId, cancellationToken);
            createdId = raced.Count == 1 && raced[0].Active ? raced[0].Id : null;
        }

        LogOutcome("applied", createdId is null ? "manager_unresolved" : "manager_provisioned");
        return createdId;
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
        string managerCode, long? resolvedManagerId, CancellationToken cancellationToken)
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

        // Manager ownership (legacy contract): a provided HIS manager code was
        // resolved/provisioned before this transaction; without one an
        // organization change clears the link, otherwise the existing manager
        // is preserved.
        var managerId = !string.IsNullOrWhiteSpace(managerCode)
            ? resolvedManagerId
            : currentOrganization != organizationId ? null : currentManagerId;

        await using (var update = new NpgsqlCommand(
            """
            UPDATE "User" SET
                name = $1, email = $2, "teamMemberNumber" = $3, "departmentId" = $4,
                position = $5, "organizationId" = $6,
                "staffBranchCode" = $7, "staffEmploymentStatus" = $8, "staffEmploymentType" = $9,
                "staffTerminationDate" = $10, "staffProfileSyncedAt" = now(),
                "managerId" = $11, "updatedAt" = now()
            WHERE id = $12 AND (
                name IS DISTINCT FROM $1 OR email IS DISTINCT FROM $2 OR
                "teamMemberNumber" IS DISTINCT FROM $3 OR "departmentId" IS DISTINCT FROM $4 OR
                position IS DISTINCT FROM $5 OR "organizationId" IS DISTINCT FROM $6 OR
                "staffBranchCode" IS DISTINCT FROM $7 OR "staffEmploymentStatus" IS DISTINCT FROM $8 OR
                "staffEmploymentType" IS DISTINCT FROM $9 OR "staffTerminationDate" IS DISTINCT FROM $10 OR
                "managerId" IS DISTINCT FROM $11
            )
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
            var changed = await update.ExecuteNonQueryAsync(cancellationToken);
            if (changed == 0)
            {
                await transaction.CommitAsync(cancellationToken);
                LogOutcome("skipped", "profile_current");
                return;
            }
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

    /// <summary>
    /// First-login onboarding for a validated Entra subject with no local link
    /// (legacy `/api/auth/me` protocol): the Graph object id must match the
    /// validated subject, Graph's employee id is the only HIS lookup key, and
    /// the local account is linked only when uniquely eligible or created with
    /// least privilege. Returns the local user id, or null when an optional
    /// upstream outcome means no account can be established.
    /// </summary>
    public async Task<long?> ProvisionAsync(
        string validatedObjectId, string? graphToken, CancellationToken cancellationToken)
    {
        if (IsLoopbackTestIssuer || string.IsNullOrWhiteSpace(graphToken))
        {
            return null;
        }

        var graphEmployeeId = await GetGraphEmployeeIdentifierAsync(
            validatedObjectId, graphToken!, cancellationToken);
        if (graphEmployeeId is null)
        {
            return null;
        }

        var (record, _) = await FetchStaffAsync(graphEmployeeId, cancellationToken);
        if (record is null)
        {
            LogOutcome("skipped", "his_not_found");
            return null;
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
        var companyName = StaffField(staff, "companyName");
        var branchName = StaffField(staff, "branchName");
        if (string.IsNullOrEmpty(name) || email is null || string.IsNullOrEmpty(departmentName) ||
            string.IsNullOrEmpty(position) || string.IsNullOrEmpty(companyName) || string.IsNullOrEmpty(branchName))
        {
            LogOutcome("skipped", "his_incomplete");
            return null;
        }

        var organizationId = await ResolveOrganizationIdAsync(companyName, cancellationToken);

        var departmentId = await ResolveDepartmentIdAsync(departmentName, organizationId, cancellationToken);
        if (departmentId is null)
        {
            LogOutcome("skipped", "department_unresolved");
            return null;
        }

        var managerCode = StaffField(staff,
            "salaryManagerEmployeeCode", "salaryManagerEmployeeId", "salaryManagerEntityCode");
        var managerId = await ResolveOrProvisionManagerAsync(managerCode, organizationId, cancellationToken);

        return await LinkOrCreateAsync(
            validatedObjectId, employeeCode, name, email, departmentId.Value, position,
            organizationId, branchName,
            NullIfEmpty(StaffField(staff, "employmentStatus")),
            NullIfEmpty(StaffField(staff, "employmentType")),
            ParseTerminationDate(StaffField(staff, "terminationDate")),
            managerId, cancellationToken);
    }

    private async Task<long?> LinkOrCreateAsync(
        string providerSubject, string employeeCode, string name, string email,
        long departmentId, string position, long organizationId, string branchName,
        string? employmentStatus, string? employmentType, DateTime? terminationDate,
        long? managerId, CancellationToken cancellationToken)
    {
        var issuer = ProviderIssuer
            ?? throw DomainException.Unavailable(
                "identity_configuration", "Identity provider configuration is unavailable");

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var existingBySubject = await FindByProviderSubjectAsync(
            connection, transaction, providerSubject, cancellationToken);
        if (existingBySubject is not null)
        {
            // Concurrent first login already linked/created the account.
            await transaction.CommitAsync(cancellationToken);
            return existingBySubject;
        }

        var matches = await ReadEmployeeMatchesAsync(
            connection, transaction, employeeCode, cancellationToken);
        if (matches.Count > 1)
        {
            LogOutcome("blocked", "identity_ambiguous");
            throw DomainException.Forbidden(
                "identity_ambiguous", "Employee code matches more than one application account");
        }

        long? targetId = null;
        if (matches.Count == 1)
        {
            if (!matches[0].Active)
            {
                LogOutcome("blocked", "identity_inactive");
                throw DomainException.Forbidden(
                    "identity_inactive", "The linked employee account is disabled");
            }

            targetId = matches[0].Id;
        }

        await using (var owner = new NpgsqlCommand(
            """SELECT id FROM "User" WHERE lower(email) = lower($1) AND id <> $2 LIMIT 1""",
            connection, transaction))
        {
            owner.Parameters.AddWithValue(email);
            owner.Parameters.AddWithValue(targetId ?? 0L);
            if (await owner.ExecuteScalarAsync(cancellationToken) is long)
            {
                LogOutcome("blocked", "identity_email_conflict");
                throw DomainException.Forbidden(
                    "identity_email_conflict", "HIS email is already linked to another account");
            }
        }

        if (targetId is not null)
        {
            await using var link = new NpgsqlCommand(
                """
                UPDATE "User" SET
                    "providerSubject" = $1, "providerIssuer" = $2, name = $3, email = $4,
                    "departmentId" = $5, position = $6, "organizationId" = $7,
                    "staffBranchCode" = $8, "staffEmploymentStatus" = $9, "staffEmploymentType" = $10,
                    "staffTerminationDate" = $11, "staffProfileSyncedAt" = now(),
                    "managerId" = $12, "updatedAt" = now()
                WHERE id = $13 AND "providerSubject" IS NULL
                """, connection, transaction);
            link.Parameters.AddWithValue(providerSubject);
            link.Parameters.AddWithValue(issuer);
            link.Parameters.AddWithValue(name);
            link.Parameters.AddWithValue(email);
            link.Parameters.AddWithValue(departmentId);
            link.Parameters.AddWithValue(position);
            link.Parameters.AddWithValue(organizationId);
            link.Parameters.AddWithValue(branchName);
            link.Parameters.AddWithValue(DbValue(employmentStatus));
            link.Parameters.AddWithValue(DbValue(employmentType));
            link.Parameters.AddWithValue(terminationDate is null ? DBNull.Value : terminationDate.Value);
            link.Parameters.AddWithValue(DbValue(managerId));
            link.Parameters.AddWithValue(targetId.Value);
            if (await link.ExecuteNonQueryAsync(cancellationToken) == 1)
            {
                await transaction.CommitAsync(cancellationToken);
                LogOutcome("applied", "identity_linked");
                return targetId;
            }

            // Another request linked this subject between the checks.
            await transaction.CommitAsync(cancellationToken);
            return await FindByProviderSubjectAsync(providerSubject, cancellationToken);
        }

        try
        {
            long createdId;
            await using (var create = new NpgsqlCommand(
                """
                INSERT INTO "User"
                    (name, email, role, "isActive", "teamMemberNumber", "departmentId", position,
                     "organizationId", "staffBranchCode", "staffEmploymentStatus", "staffEmploymentType",
                     "staffTerminationDate", "staffProfileSyncedAt", "managerId",
                     "providerSubject", "providerIssuer", "updatedAt")
                VALUES ($1, $2, 'teamMember', true, $3, $4, $5, $6, $7, $8, $9, $10, now(), $11, $12, $13, now())
                RETURNING id
                """, connection, transaction))
            {
                create.Parameters.AddWithValue(name);
                create.Parameters.AddWithValue(email);
                create.Parameters.AddWithValue(employeeCode);
                create.Parameters.AddWithValue(departmentId);
                create.Parameters.AddWithValue(position);
                create.Parameters.AddWithValue(organizationId);
                create.Parameters.AddWithValue(branchName);
                create.Parameters.AddWithValue(DbValue(employmentStatus));
                create.Parameters.AddWithValue(DbValue(employmentType));
                create.Parameters.AddWithValue(terminationDate is null ? DBNull.Value : terminationDate.Value);
                create.Parameters.AddWithValue(DbValue(managerId));
                create.Parameters.AddWithValue(providerSubject);
                create.Parameters.AddWithValue(issuer);
                createdId = Convert.ToInt64(await create.ExecuteScalarAsync(cancellationToken));
            }

            await transaction.CommitAsync(cancellationToken);
            LogOutcome("applied", "identity_created");
            return createdId;
        }
        catch (PostgresException exception) when (exception.SqlState == "23505")
        {
            await transaction.RollbackAsync(CancellationToken.None);
            var raced = await FindByProviderSubjectAsync(providerSubject, cancellationToken);
            if (raced is not null)
            {
                LogOutcome("applied", "identity_concurrent_winner");
                return raced;
            }

            LogOutcome("blocked", "identity_conflict");
            throw DomainException.Forbidden(
                "identity_conflict", "The HIS identity conflicts with an existing account");
        }
    }

    private async Task<long?> FindByProviderSubjectAsync(
        string providerSubject, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await FindByProviderSubjectAsync(connection, null, providerSubject, cancellationToken);
    }

    private static async Task<long?> FindByProviderSubjectAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string providerSubject, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """SELECT id FROM "User" WHERE "providerSubject" = $1 LIMIT 1""", connection, transaction);
        command.Parameters.AddWithValue(providerSubject);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? null : Convert.ToInt64(value);
    }

    private string? ProviderIssuer =>
        configuration[AppSettings.OidcIssuer] is { Length: > 0 } issuer
            ? issuer
            : configuration[AppSettings.OidcAuthority];

    private bool IsLoopbackTestIssuer =>
        Uri.TryCreate(
            configuration[AppSettings.OidcAuthority] ?? configuration[AppSettings.OidcIssuer],
            UriKind.Absolute, out var authority) && authority.IsLoopback;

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
