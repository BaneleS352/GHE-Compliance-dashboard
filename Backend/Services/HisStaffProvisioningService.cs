using System.Text.Json;
using Backend.Configuration;
using Backend.Database;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// HIS staff provisioning for local employee authentication (port of Node
/// `provisionStaffFromHIS`): fetches the verified staff record for an
/// employee code from the allow-listed HTTPS HIS endpoint, validates the
/// contract fields, maps companyName → organization through the explicit
/// STAFF_COMPANY_ORG_MAP setting, resolves/creates the organization-scoped
/// department, resolves the manager, and creates or updates the local user
/// with local-auth enablement. Local role and isActive are never granted by
/// HIS; app permissions remain local authority.
/// </summary>
public sealed class HisStaffProvisioningService(
    NpgsqlDataSource dataSource,
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration)
{
    public const string ReasonDisabled = "disabled";
    public const string ReasonConfiguration = "configuration";
    public const string ReasonCompanyUnmapped = "company_unmapped";
    public const string ReasonBranchUnmapped = ReasonCompanyUnmapped;
    public const string ReasonIdentityMismatch = "identity_mismatch";
    public const string ReasonAmbiguous = "ambiguous";
    public const string ReasonInvalidResponse = "invalid_response";
    public const string ReasonNotFound = "not_found";
    public const string ReasonHisUnavailable = "his_unavailable";

    private static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(10);

    public bool Enabled =>
        string.Equals(configuration[AppSettings.LocalAuthEnabled], "true", StringComparison.OrdinalIgnoreCase);

    public bool IsTemporaryFailure(string reason) =>
        reason.StartsWith("his_", StringComparison.Ordinal) ||
        reason is ReasonConfiguration or ReasonDisabled;

    public sealed class StaffProvisioningException(string reason) : Exception(reason)
    {
        public string Reason { get; } = reason;
    }

    public sealed record ProvisionedUser(
        long Id,
        string Email,
        string Name,
        string Role,
        bool LocalAuthEnabled,
        bool IsActive,
        string? PasswordHash,
        bool PasswordEnrollmentRequired);

    public async Task<ProvisionedUser> ProvisionAsync(
        string employeeCodeInput, CancellationToken cancellationToken)
    {
        if (!Enabled)
        {
            throw new StaffProvisioningException(ReasonDisabled);
        }

        var hisBaseUrl = configuration[AppSettings.HisBaseUrl];
        var hisToken = configuration[AppSettings.HisToken];
        if (string.IsNullOrWhiteSpace(hisBaseUrl) ||
            !Uri.TryCreate(hisBaseUrl, UriKind.Absolute, out var hisUri) ||
            hisUri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(hisUri.UserInfo) ||
            hisUri.Query.Length > 0 ||
            hisUri.Fragment.Length > 0)
        {
            throw new StaffProvisioningException(ReasonConfiguration);
        }

        var allowList = configuration[AppSettings.HisAllowedHosts]?
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (allowList is { Count: > 0 } && !allowList.Contains(hisUri.Host))
        {
            throw new StaffProvisioningException(ReasonConfiguration);
        }

        var record = await FetchVerifiedStaffAsync(hisUri, hisToken, employeeCodeInput.Trim(), cancellationToken);
        var employeeCode = StaffField(record, "employeeCode");
        var name = StaffField(record, "fullName", "fUllName");
        var email = ValidEmail(StaffField(record, "email"));
        var departmentName = StaffField(record, "departmentName");
        var position = StaffField(record, "jobTitle");
        var companyName = StaffField(record, "companyName");
        var branchName = StaffField(record, "branchName");
        if (employeeCode.Length == 0 || name.Length == 0 || email.Length == 0 ||
            departmentName.Length == 0 || position.Length == 0 || companyName.Length == 0 || branchName.Length == 0)
        {
            throw new StaffProvisioningException(ReasonInvalidResponse);
        }

        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;

        var organizationId = await ResolveOrganizationAsync(connection, companyName, cancellationToken);
        var departmentId = await ResolveDepartmentIdAsync(
            connection, departmentName, organizationId, cancellationToken);
        if (departmentId is null)
        {
            throw new StaffProvisioningException(ReasonInvalidResponse);
        }

        long? existingId = null;
        string? existingEmail = null;
        bool existingIsActive = true;
        await using (var matches = new NpgsqlCommand(
            """
            SELECT id, email, "isActive" FROM "User"
            WHERE lower(trim("teamMemberNumber")) = lower($1)
            LIMIT 2
            """, connection))
        {
            matches.Parameters.AddWithValue(employeeCode);
            await using var reader = await matches.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (existingId.HasValue)
                {
                    throw new StaffProvisioningException(ReasonAmbiguous);
                }

                existingId = reader.GetInt64(0);
                existingEmail = Db.GetNullableString(reader, 1);
                existingIsActive = reader.GetBoolean(2);
            }
        }

        if (existingId.HasValue && !existingIsActive)
        {
            throw new StaffProvisioningException(ReasonIdentityMismatch);
        }

        await using (var emailOwner = new NpgsqlCommand(
            "SELECT id FROM \"User\" WHERE email = $1", connection))
        {
            emailOwner.Parameters.AddWithValue(email);
            var owner = await emailOwner.ExecuteScalarAsync(cancellationToken) as long?;
            if (owner.HasValue && owner.Value != existingId)
            {
                throw new StaffProvisioningException(ReasonIdentityMismatch);
            }
        }

        var managerCode = StaffField(record,
            "salaryManagerEmployeeCode", "salaryManagerEmployeeId", "salaryManagerEntityCode");
        var managerId = managerCode.Length > 0
            ? await ResolveManagerAsync(connection, hisUri, hisToken, managerCode, organizationId, cancellationToken)
            : null;

        var employmentStatus = StaffField(record, "employmentStatus");
        var employmentType = StaffField(record, "employmentType");
        var termination = StaffField(record, "terminationDate");
        DateTime? terminationDate = null;
        if (termination.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(
                termination, "^0001-01-01(?:T00:00:00(?:\\.0+)?)?Z?$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            terminationDate = DateTime.TryParse(
                termination, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var parsed) ? parsed : null;
        }

        if (existingId.HasValue)
        {
            await using (var update = new NpgsqlCommand(
                """
                UPDATE "User"
                SET name = $1, email = $2, "teamMemberNumber" = $3, "departmentId" = $4,
                    position = $5, "organizationId" = $6, "staffBranchCode" = $7,
                    "staffEmploymentStatus" = $8, "staffEmploymentType" = $9,
                    "staffProfileSyncedAt" = now(), "staffTerminationDate" = $10,
                    "managerId" = $11,
                    "localAuthEnabled" = true,
                    "updatedAt" = now(),
                    "passwordEnrollmentRequired" = CASE WHEN "passwordHash" IS NULL THEN true ELSE "passwordEnrollmentRequired" END
                WHERE id = $12 AND (
                    name IS DISTINCT FROM $1 OR email IS DISTINCT FROM $2 OR
                    "teamMemberNumber" IS DISTINCT FROM $3 OR "departmentId" IS DISTINCT FROM $4 OR
                    position IS DISTINCT FROM $5 OR "organizationId" IS DISTINCT FROM $6 OR
                    "staffBranchCode" IS DISTINCT FROM $7 OR "staffEmploymentStatus" IS DISTINCT FROM $8 OR
                    "staffEmploymentType" IS DISTINCT FROM $9 OR "staffTerminationDate" IS DISTINCT FROM $10 OR
                    "managerId" IS DISTINCT FROM $11 OR "localAuthEnabled" IS DISTINCT FROM true OR
                    ("passwordHash" IS NULL AND "passwordEnrollmentRequired" IS DISTINCT FROM true)
                )
                RETURNING id, email, name, role, "localAuthEnabled", "isActive",
                          "passwordHash", "passwordEnrollmentRequired"
                """, connection))
            {
                FillProfileParameters(update, name, email, employeeCode, departmentId, position,
                    organizationId, branchName, employmentStatus, employmentType, terminationDate, managerId);
                update.Parameters.AddWithValue(existingId.Value);
                return await ReadProvisionedAsync(update, connection, cancellationToken)
                    ?? await ReadProvisionedByIdAsync(connection, existingId.Value, cancellationToken);
            }
        }

        await using (var create = new NpgsqlCommand(
            """
            INSERT INTO "User"
                (name, email, role, "isActive", "teamMemberNumber", "departmentId", position,
                 "organizationId", "staffBranchCode", "staffEmploymentStatus", "staffEmploymentType",
                 "staffProfileSyncedAt", "staffTerminationDate", "managerId",
                 "localAuthEnabled", "passwordEnrollmentRequired", "updatedAt")
            VALUES ($1, $2, 'teamMember', true, $3, $4, $5, $6, $7, $8, $9, now(), $10, $11, true, true, now())
            RETURNING id, email, name, role, "localAuthEnabled", "isActive",
                      NULL::text AS "passwordHash", "passwordEnrollmentRequired"
            """, connection))
        {
            FillProfileParameters(create, name, email, employeeCode, departmentId, position,
                organizationId, branchName, employmentStatus, employmentType, terminationDate, managerId);
            try
            {
                return await ReadProvisionedAsync(create, connection, cancellationToken)
                    ?? throw new StaffProvisioningException(ReasonInvalidResponse);
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                throw new StaffProvisioningException(ReasonIdentityMismatch);
            }
        }
    }

    private static void FillProfileParameters(
        NpgsqlCommand command, string name, string email, string employeeCode, long? departmentId,
        string position, long organizationId, string branchName, string employmentStatus,
        string employmentType, DateTime? terminationDate, long? managerId)
    {
        command.Parameters.AddWithValue(name);
        command.Parameters.AddWithValue(email);
        command.Parameters.AddWithValue(employeeCode);
        command.Parameters.AddWithValue(Db.BigInt(departmentId));
        command.Parameters.AddWithValue(position);
        command.Parameters.AddWithValue(organizationId);
        command.Parameters.AddWithValue(branchName);
        command.Parameters.AddWithValue(Db.Text(employmentStatus.Length > 0 ? employmentStatus : null));
        command.Parameters.AddWithValue(Db.Text(employmentType.Length > 0 ? employmentType : null));
        command.Parameters.AddWithValue(Db.Timestamp(terminationDate));
        command.Parameters.AddWithValue(Db.BigInt(managerId));
    }

    private static async Task<ProvisionedUser?> ReadProvisionedAsync(
        NpgsqlCommand command, NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        // The local-auth flag is enabled by the provisioning write itself; the
        // returned localAuthEnabled row state must agree.
        if (!reader.GetBoolean(4))
        {
            throw new StaffProvisioningException(ReasonIdentityMismatch);
        }

        return new ProvisionedUser(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetBoolean(4),
            reader.GetBoolean(5),
            Db.GetNullableString(reader, 6),
            reader.GetBoolean(7));
    }

    private static async Task<ProvisionedUser> ReadProvisionedByIdAsync(
        NpgsqlConnection connection, long userId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT id, email, name, role, "localAuthEnabled", "isActive",
                   "passwordHash", "passwordEnrollmentRequired"
            FROM "User" WHERE id = $1
            """, connection);
        command.Parameters.AddWithValue(userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || !reader.GetBoolean(4))
        {
            throw new StaffProvisioningException(ReasonIdentityMismatch);
        }

        return new ProvisionedUser(
            reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.GetBoolean(4), reader.GetBoolean(5), Db.GetNullableString(reader, 6), reader.GetBoolean(7));
    }

    private async Task<long> ResolveOrganizationAsync(
        NpgsqlConnection connection, string companyName, CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, string> map;
        try
        {
            map = StaffOrganizationMap.Parse(StaffOrganizationMap.ConfigurationValue(configuration));
        }
        catch (InvalidOperationException)
        {
            throw new StaffProvisioningException(ReasonConfiguration);
        }

        var shortCode = StaffOrganizationMap.ShortCodeFor(map, companyName);
        if (shortCode is null)
        {
            throw new StaffProvisioningException(ReasonCompanyUnmapped);
        }

        await using var command = new NpgsqlCommand(
            "SELECT id FROM \"Organization\" WHERE \"shortCode\" = $1", connection);
        command.Parameters.AddWithValue(shortCode);
        if (await command.ExecuteScalarAsync(cancellationToken) is not long organizationId)
        {
            throw new StaffProvisioningException(ReasonCompanyUnmapped);
        }

        return organizationId;
    }

    private static async Task<long?> ResolveDepartmentIdAsync(
        NpgsqlConnection connection, string name, long organizationId, CancellationToken cancellationToken)
    {
        var clean = name.Trim();
        if (clean.Length == 0)
        {
            return null;
        }

        await using var existing = new NpgsqlCommand(
            "SELECT id FROM \"Department\" WHERE name = $1 AND \"organizationId\" = $2", connection);
        existing.Parameters.AddWithValue(clean);
        existing.Parameters.AddWithValue(organizationId);
        if (await existing.ExecuteScalarAsync(cancellationToken) is long found)
        {
            return found;
        }

        await using var create = new NpgsqlCommand(
            """
            INSERT INTO "Department" (name, "organizationId", "updatedAt")
            VALUES ($1, $2, now())
            RETURNING id
            """, connection);
        create.Parameters.AddWithValue(clean);
        create.Parameters.AddWithValue(organizationId);
        try
        {
            return (long)(await create.ExecuteScalarAsync(cancellationToken))!;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await using var retry = new NpgsqlCommand(
                "SELECT id FROM \"Department\" WHERE name = $1 AND \"organizationId\" = $2", connection);
            retry.Parameters.AddWithValue(clean);
            retry.Parameters.AddWithValue(organizationId);
            return await retry.ExecuteScalarAsync(cancellationToken) as long?;
        }
    }

    private async Task<long?> ResolveManagerAsync(
        NpgsqlConnection connection, Uri hisUri, string? hisToken,
        string managerCode, long organizationId, CancellationToken cancellationToken)
    {
        if (managerCode.Length == 0)
        {
            return null;
        }

        await using var matches = new NpgsqlCommand(
            """
            SELECT id FROM "User"
            WHERE lower("teamMemberNumber") = lower($1) AND "organizationId" = $2
            LIMIT 2
            """, connection);
        matches.Parameters.AddWithValue(managerCode);
        matches.Parameters.AddWithValue(organizationId);
        var count = 0;
        long? uniqueId = null;
        await using (var reader = await matches.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                count++;
                uniqueId ??= reader.GetInt64(0);
            }
        }

        if (count > 1)
        {
            return null;
        }

        try
        {
            var managerRecord = await FetchVerifiedStaffAsync(hisUri, hisToken, managerCode, cancellationToken);
            if (StaffField(managerRecord, "employeeCode").Length == 0)
            {
                return null;
            }

            var managerName = StaffField(managerRecord, "fullName", "fUllName");
            var managerEmail = ValidEmail(StaffField(managerRecord, "email"));
            var managerDepartmentName = StaffField(managerRecord, "departmentName");
            var managerPosition = StaffField(managerRecord, "jobTitle");
            var managerCompanyName = StaffField(managerRecord, "companyName");
            var managerBranch = StaffField(managerRecord, "branchName");
            if (managerName.Length == 0 || managerEmail.Length == 0 ||
                managerDepartmentName.Length == 0 || managerPosition.Length == 0 || managerCompanyName.Length == 0 ||
                managerBranch.Length == 0 ||
                await ResolveOrganizationAsync(connection, managerCompanyName, cancellationToken) != organizationId)
            {
                return null;
            }

            var managerDepartmentId = await ResolveDepartmentIdAsync(
                connection, managerDepartmentName, organizationId, cancellationToken);
            if (managerDepartmentId is null)
            {
                return null;
            }

            if (uniqueId is not null)
            {
                await using var update = new NpgsqlCommand(
                    """
                    UPDATE "User" SET name = $1, email = $2, "departmentId" = $3,
                        position = $4, "staffBranchCode" = $5,
                        "staffEmploymentStatus" = $6, "staffEmploymentType" = $7,
                        "staffTerminationDate" = $8, "staffProfileSyncedAt" = now(),
                        "updatedAt" = now()
                    WHERE id = $9 AND "isActive" = true
                      AND (name IS DISTINCT FROM $1 OR email IS DISTINCT FROM $2 OR
                           "departmentId" IS DISTINCT FROM $3 OR position IS DISTINCT FROM $4 OR
                           "staffBranchCode" IS DISTINCT FROM $5 OR
                           "staffEmploymentStatus" IS DISTINCT FROM $6 OR
                           "staffEmploymentType" IS DISTINCT FROM $7 OR
                           "staffTerminationDate" IS DISTINCT FROM $8)
                      AND NOT EXISTS (SELECT 1 FROM "User" owner WHERE lower(owner.email) = lower($2) AND owner.id <> $9)
                    """, connection);
                update.Parameters.AddWithValue(managerName);
                update.Parameters.AddWithValue(managerEmail);
                update.Parameters.AddWithValue(managerDepartmentId.Value);
                update.Parameters.AddWithValue(managerPosition);
                update.Parameters.AddWithValue(managerBranch);
                update.Parameters.AddWithValue(Db.Text(NullIfEmpty(StaffField(managerRecord, "employmentStatus"))));
                update.Parameters.AddWithValue(Db.Text(NullIfEmpty(StaffField(managerRecord, "employmentType"))));
                update.Parameters.AddWithValue(Db.Timestamp(ParseTerminationDate(StaffField(managerRecord, "terminationDate"))));
                update.Parameters.AddWithValue(uniqueId.Value);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        catch (StaffProvisioningException)
        {
            return null;
        }

        return uniqueId;
    }

    private async Task<Dictionary<string, string>> FetchVerifiedStaffAsync(
        Uri hisUri, string? hisToken, string employeeCode, CancellationToken cancellationToken)
    {
        // The configured UAT contract uses `employeeId`; some deployments
        // expose the same lookup as `employeeCode`. Try the documented
        // parameter first, then the alternate name.
        foreach (var parameter in (string[])["employeeId", "employeeCode"])
        {
            var record = await FetchStaffByAsync(hisUri, hisToken, employeeCode, parameter, cancellationToken);
            if (record is not null)
            {
                var returnedCode = StaffField(record, "employeeCode");
                if (returnedCode.Length == 0 ||
                    !string.Equals(returnedCode, employeeCode.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new StaffProvisioningException("his_identity_mismatch");
                }

                return record;
            }
        }

        throw new StaffProvisioningException(ReasonNotFound);
    }

    private async Task<Dictionary<string, string>?> FetchStaffByAsync(
        Uri hisUri, string? hisToken, string employeeCode, string parameterName,
        CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient("HIS");
        client.Timeout = HttpTimeout;
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{hisUri.GetLeftPart(UriPartial.Authority)}{hisUri.PathAndQuery}?{parameterName}={Uri.EscapeDataString(employeeCode)}");
        request.Headers.Accept.ParseAdd("application/json");
        if (!string.IsNullOrWhiteSpace(hisToken))
        {
            request.Headers.Authorization = new("Bearer", hisToken);
        }

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException)
        {
            throw new StaffProvisioningException("his_network_error");
        }
        catch (TaskCanceledException)
        {
            throw new StaffProvisioningException("his_timeout");
        }

        using (response)
        {
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return null;
            }

            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
                response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                throw new StaffProvisioningException("his_auth_rejected");
            }

            if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            {
                throw new StaffProvisioningException("his_rate_limited");
            }

            if ((int)response.StatusCode >= 500)
            {
                throw new StaffProvisioningException("his_server_error");
            }

            if (response.StatusCode == System.Net.HttpStatusCode.BadRequest ||
                response.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new StaffProvisioningException("his_http_error");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            JsonDocument document;
            try
            {
                document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            }
            catch (JsonException)
            {
                throw new StaffProvisioningException(ReasonInvalidResponse);
            }

            using (document)
            {
                var root = document.RootElement;
                if (!root.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True)
                {
                    return null;
                }

                List<JsonElement> records = [];
                if (root.TryGetProperty("data", out var data))
                {
                    if (data.ValueKind == JsonValueKind.Array)
                    {
                        records.AddRange(data.EnumerateArray());
                    }
                    else if (data.ValueKind == JsonValueKind.Object)
                    {
                        records.Add(data);
                    }
                }

                if (records.Count == 0)
                {
                    return null;
                }

                if (records.Count > 1)
                {
                    throw new StaffProvisioningException(ReasonAmbiguous);
                }

                var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in records[0].EnumerateObject())
                {
                    var value = property.Value.ValueKind switch
                    {
                        JsonValueKind.String => property.Value.GetString(),
                        JsonValueKind.Number => property.Value.GetRawText(),
                        _ => null,
                    };
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        fields[property.Name] = value!;
                    }
                }

                return fields;
            }
        }
    }

    private static string StaffField(IReadOnlyDictionary<string, string> record, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (record.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return "";
    }

    private static string? NullIfEmpty(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static DateTime? ParseTerminationDate(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || System.Text.RegularExpressions.Regex.IsMatch(
                value, "^0001-01-01(?:T00:00:00(?:\\.0+)?)?Z?$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            return null;
        }

        return DateTime.TryParse(
            value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var parsed) ? parsed : null;
    }

    private static string ValidEmail(string candidate) =>
        candidate.Contains('@', StringComparison.Ordinal) && !candidate.Contains(' ', StringComparison.Ordinal)
            ? candidate
            : "";
}
