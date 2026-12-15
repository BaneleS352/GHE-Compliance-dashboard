using Backend.Contracts;
using Backend.Database;
using Backend.Security;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// Declaration read paths: list, stats, detail, audit. Port of the read
/// halves of <c>routes/declarations.ts</c>. Response mapping mirrors Node
/// `declarationResponse`: immutable snapshot values win over current profile
/// values, and numeric identifiers serialize as JSON numbers.
/// </summary>
public sealed partial class DeclarationService
{
    private readonly NpgsqlDataSource dataSource;
    private readonly WorkflowService workflow;
    private readonly NotificationService notifications;
    private readonly string? hrApproverEmployeeCode;

    public DeclarationService(
        NpgsqlDataSource dataSource,
        WorkflowService workflow,
        NotificationService notifications,
        IConfiguration? configuration = null)
    {
        this.dataSource = dataSource;
        this.workflow = workflow;
        this.notifications = notifications;
        hrApproverEmployeeCode = configuration?[Backend.Configuration.AppSettings.HrApproverEmployeeCode]?.Trim();
    }

    public DeclarationService(NpgsqlDataSource dataSource)
        : this(
            dataSource,
            new WorkflowService(dataSource),
            new NotificationService(new EnvConfiguration()))
    {
    }

    public static readonly string[] ValidStatuses = DeclarationStatus.All;

    private const string FullLoadSql = """
        SELECT d."declarationPk", d.id, d.type, d.value, d.status, d.priority,
               d."organizationId", d."eventDate", d."submittedAt",
               d."declarerUserId", d."currentApproverUserId", d."updatedAt",
               s."declarerName", s."employeeNumber", s."positionTitle",
               s."department", s."managerDisplayName",
               det.description, det.occasion, det.relationship, det."receivedGiven",
               det."fromField", det."contactPerson", det."biddingProcess",
               det."contractNegotiation", det.instances, det."publicOfficial", det.substantiation,
               cp.name AS counterparty_name,
               du.name AS declarer_name, du."teamMemberNumber" AS declarer_tmn,
               du.position AS declarer_position, dep.name AS declarer_department,
               dorg.name AS declaration_org_name, uorg.name AS declarer_org_name,
               team.name AS team_name, au.name AS approver_name
        FROM "Declaration" d
        LEFT JOIN "DeclarationSnapshot" s ON s."declarationPk" = d."declarationPk"
        LEFT JOIN "DeclarationDetail" det ON det."declarationPk" = d."declarationPk"
        LEFT JOIN "Counterparty" cp ON cp.id = d."counterpartyId"
        LEFT JOIN "User" du ON du.id = d."declarerUserId"
        LEFT JOIN "Department" dep ON dep.id = du."departmentId"
        LEFT JOIN "Organization" dorg ON dorg.id = d."organizationId"
        LEFT JOIN "Organization" uorg ON uorg.id = du."organizationId"
        LEFT JOIN "Team" team ON team.id = du."teamId"
        LEFT JOIN "User" au ON au.id = d."currentApproverUserId"
        WHERE d.id = $1
        """;

    internal sealed record DeclarationRow(
        long Pk,
        string Id,
        string Type,
        decimal Value,
        string Status,
        string Priority,
        long? OrganizationId,
        DateTime? EventDate,
        DateTime? SubmittedAt,
        long? DeclarerUserId,
        long? CurrentApproverUserId,
        DateTime UpdatedAt,
        string? SnapshotDeclarerName,
        string? SnapshotEmployeeNumber,
        string? SnapshotPositionTitle,
        string? SnapshotDepartment,
        string? SnapshotManagerDisplayName,
        string? Description,
        string? Occasion,
        string? Relationship,
        string? ReceivedGiven,
        string? FromField,
        string? ContactPerson,
        string? BiddingProcess,
        string? ContractNegotiation,
        string? Instances,
        string? PublicOfficial,
        string? Substantiation,
        string? CounterpartyName,
        string? DeclarerName,
        string? DeclarerTeamMemberNumber,
        string? DeclarerPosition,
        string? DeclarerDepartment,
        string? DeclarationOrganizationName,
        string? DeclarerOrganizationName,
        string? TeamName,
        string? ApproverName);

    internal static DeclarationRow ReadRow(NpgsqlDataReader reader)
    {
        return new DeclarationRow(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetDecimal(3),
            reader.GetString(4),
            reader.GetString(5),
            Db.GetNullableInt64(reader, 6),
            Db.GetNullableDateTime(reader, 7),
            Db.GetNullableDateTime(reader, 8),
            Db.GetNullableInt64(reader, 9),
            Db.GetNullableInt64(reader, 10),
            reader.GetDateTime(11),
            Db.GetNullableString(reader, 12),
            Db.GetNullableString(reader, 13),
            Db.GetNullableString(reader, 14),
            Db.GetNullableString(reader, 15),
            Db.GetNullableString(reader, 16),
            Db.GetNullableString(reader, 17),
            Db.GetNullableString(reader, 18),
            Db.GetNullableString(reader, 19),
            Db.GetNullableString(reader, 20),
            Db.GetNullableString(reader, 21),
            Db.GetNullableString(reader, 22),
            Db.GetNullableString(reader, 23),
            Db.GetNullableString(reader, 24),
            Db.GetNullableString(reader, 25),
            Db.GetNullableString(reader, 26),
            Db.GetNullableString(reader, 27),
            Db.GetNullableString(reader, 28),
            Db.GetNullableString(reader, 29),
            Db.GetNullableString(reader, 30),
            Db.GetNullableString(reader, 31),
            Db.GetNullableString(reader, 32),
            Db.GetNullableString(reader, 33),
            Db.GetNullableString(reader, 34),
            Db.GetNullableString(reader, 35),
            Db.GetNullableString(reader, 36));
    }

    private static string ToIsoDate(DateTime? value)
    {
        if (value is null)
        {
            return "";
        }

        return DateOnly.FromDateTime(value.Value).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static string? ToIsoTimestamp(DateTime? value) =>
        value is null
            ? null
            : value.Value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<List<DeclarationFileDto>> LoadFilesAsync(
        NpgsqlConnection connection, long declarationPk, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT f.id, f."originalName", f.size, f."mimeType", f."uploadedAt"
            FROM "DeclarationFile" l
            INNER JOIN "UploadedFile" f ON f.id = l."fileId"
            WHERE l."declarationPk" = $1
            ORDER BY f."uploadedAt" ASC, f.id ASC
            """;
        var files = new List<DeclarationFileDto>();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(declarationPk);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var fileId = reader.GetInt64(0);
            files.Add(new DeclarationFileDto(
                fileId,
                reader.GetString(1),
                reader.GetInt64(2),
                reader.GetString(3),
                $"/api/files/{fileId}",
                reader.GetDateTime(4)));
        }

        return files;
    }

    internal static DeclarationResponse MapResponse(DeclarationRow row, IReadOnlyList<DeclarationFileDto> files)
    {
        return new DeclarationResponse(
            row.Id,
            row.SnapshotDeclarerName ?? row.DeclarerName ?? "",
            row.DeclarerUserId,
            row.SnapshotEmployeeNumber ?? row.DeclarerTeamMemberNumber ?? "",
            row.SnapshotManagerDisplayName ?? "",
            row.SnapshotPositionTitle ?? row.DeclarerPosition ?? "",
            row.SnapshotDepartment ?? row.DeclarerDepartment ?? "",
            row.DeclarationOrganizationName ?? row.DeclarerOrganizationName,
            row.TeamName,
            row.Type,
            row.CounterpartyName ?? "",
            row.Value,
            ToIsoDate(row.SubmittedAt),
            row.ApproverName ?? "",
            row.CurrentApproverUserId,
            row.Status,
            row.Priority,
            row.Description ?? "",
            row.Relationship ?? "",
            row.ReceivedGiven ?? "",
            row.FromField ?? "",
            row.ContactPerson ?? "",
            row.BiddingProcess ?? "",
            row.ContractNegotiation,
            row.Occasion ?? "",
            ToIsoDate(row.EventDate),
            row.Instances ?? "",
            row.PublicOfficial ?? "",
            row.Substantiation,
            files,
            row.OrganizationId);
    }

    /// <summary>Access checks for direct-ID reads, ported from the Node route
    /// guards: team-member ownership, organization boundary, and the
    /// snapshot-based line-manager department restriction.</summary>
    private static void RequireReadAccess(
        CurrentUser caller, DeclarationRow row, string snapshotDepartment,
        bool assignedConfiguredHrApprover = false)
    {
        if (UserAccessPolicy.IsTeamMember(caller) && !UserAccessPolicy.IsApprover(caller) &&
            row.DeclarerUserId?.ToString(System.Globalization.CultureInfo.InvariantCulture) != caller.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))
        {
            throw DomainException.Forbidden("cannot_view_other_user", "Cannot view another user's declaration");
        }

        if (DeclarationAccessPolicy.IsOutsideOrganizationScope(caller, row.OrganizationId) &&
            !assignedConfiguredHrApprover)
        {
            throw DomainException.Forbidden("cannot_view_other_organization", "Cannot view declaration from another organization");
        }

        if (DeclarationAccessPolicy.IsCrossDepartmentLineManager(caller, snapshotDepartment))
        {
            throw DomainException.Forbidden("outside_department", "Access denied: declaration is outside your department");
        }
    }

    // ---------- GET /api/declarations ----------

    public async Task<IReadOnlyList<DeclarationResponse>> ListAsync(
        CurrentUser caller,
        string? status,
        string? search,
        int limit,
        int offset,
        CancellationToken cancellationToken)
    {
        var take = limit is > 0 ? Math.Min(limit, 100) : 100;
        var skip = Math.Max(offset, 0);
        var boundedSearch = Sanitizer.BoundedSearch(search);
        var validStatus = status is not null && ValidStatuses.Contains(status, StringComparer.Ordinal)
            ? status
            : null;

        var sql = """
            SELECT d."declarationPk", d.id, d.type, d.value, d.status, d.priority,
                   d."organizationId", d."eventDate", d."submittedAt",
                   d."declarerUserId", d."currentApproverUserId", d."updatedAt",
                   s."declarerName", s."employeeNumber", s."positionTitle",
                   s."department", s."managerDisplayName",
                   det.description, det.occasion, det.relationship, det."receivedGiven",
                   det."fromField", det."contactPerson", det."biddingProcess",
                   det."contractNegotiation", det.instances, det."publicOfficial", det.substantiation,
                   cp.name AS counterparty_name,
                   du.name AS declarer_name, du."teamMemberNumber" AS declarer_tmn,
                   du.position AS declarer_position, dep.name AS declarer_department,
                   dorg.name AS declaration_org_name, uorg.name AS declarer_org_name,
                   team.name AS team_name, au.name AS approver_name
            FROM "Declaration" d
            LEFT JOIN "DeclarationSnapshot" s ON s."declarationPk" = d."declarationPk"
            LEFT JOIN "DeclarationDetail" det ON det."declarationPk" = d."declarationPk"
            LEFT JOIN "Counterparty" cp ON cp.id = d."counterpartyId"
            LEFT JOIN "User" du ON du.id = d."declarerUserId"
            LEFT JOIN "Department" dep ON dep.id = du."departmentId"
            LEFT JOIN "Organization" dorg ON dorg.id = d."organizationId"
            LEFT JOIN "Organization" uorg ON uorg.id = du."organizationId"
            LEFT JOIN "Team" team ON team.id = du."teamId"
            LEFT JOIN "User" au ON au.id = d."currentApproverUserId"
            WHERE ($1::text IS NULL OR d.status = $1)
              AND ($2::bigint IS NULL OR d."organizationId" = $2)
              AND ($3::bigint IS NULL OR d."declarerUserId" = $3)
              AND ($4::text IS NULL OR s."department" = $4)
              AND ($5::text IS NULL OR d.id ILIKE $5
                   OR s."declarerName" ILIKE $5
                   OR cp.name ILIKE $5
                   OR det.description ILIKE $5)
            ORDER BY d."submittedAt" DESC NULLS LAST
            LIMIT $6 OFFSET $7
            """;

        long? orgFilter = caller.OrganizationId is { Length: > 0 } orgText && long.TryParse(orgText, out var orgPk)
            ? orgPk
            : null;
        long? declarerFilter = null;
        string? departmentFilter = null;
        if (UserAccessPolicy.IsTeamMember(caller) && !UserAccessPolicy.IsApprover(caller))
        {
            declarerFilter = caller.Id;
        }
        else if (UserAccessPolicy.IsApprover(caller) &&
                 string.Equals(caller.Position, "Line Manager", StringComparison.Ordinal) &&
                 !string.IsNullOrEmpty(caller.Department))
        {
            departmentFilter = caller.Department;
        }

        var results = new List<DeclarationResponse>();
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        var rowsByPk = new Dictionary<long, DeclarationRow>();
        await using (var command = new NpgsqlCommand(sql, connection))
        {
            command.Parameters.AddWithValue(Db.Text(validStatus));
            command.Parameters.AddWithValue(Db.BigInt(orgFilter));
            command.Parameters.AddWithValue(Db.BigInt(declarerFilter));
            command.Parameters.AddWithValue(Db.Text(departmentFilter));
            command.Parameters.AddWithValue(boundedSearch.Length > 0 ? Db.Text($"%{boundedSearch}%") : DBNull.Value);
            command.Parameters.AddWithValue(take);
            command.Parameters.AddWithValue(skip);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = ReadRow(reader);
                rowsByPk[row.Pk] = row;
            }
        }

        // The list reader must be fully closed before the per-row file queries
        // run on the same connection: Npgsql has no MARS, so starting a second
        // command while a reader is open throws NpgsqlOperationInProgressException.
        foreach (var row in rowsByPk.Values)
        {
            results.Add(MapResponse(row, await LoadFilesAsync(connection, row.Pk, cancellationToken)));
        }

        return results;
    }

    // ---------- GET /api/declarations/stats ----------

    public async Task<DeclarationStatsResponse> GetStatsAsync(
        CurrentUser caller, CancellationToken cancellationToken)
    {
        UserAccessPolicy.RequireAdminOrApprover(caller);
        var orgId = caller.OrganizationId is { Length: > 0 } orgText && long.TryParse(orgText, out var orgPk)
            ? orgPk
            : (long?)null;

        // Agreed dashboard read models come from the scoped reporting views;
        // direct aggregation is the fallback for databases where the views do
        // not exist yet (port of the Node stats route).
        List<(string Status, long Count, decimal TotalValue)>? statusRows = null;
        List<(string Month, long Approved, long Declined)>? monthlyRows = null;
        List<(string Type, long Count)>? typeRows = null;
        try
        {
            statusRows = await QueryViewStatusSummaryAsync(orgId, cancellationToken);
            monthlyRows = await QueryViewMonthlyAsync(orgId, cancellationToken);
            typeRows = await QueryViewTypeBreakdownAsync(orgId, cancellationToken);
        }
        catch (NpgsqlException)
        {
            // Fall through to direct aggregation.
        }

        if (statusRows is null || monthlyRows is null || typeRows is null)
        {
            return await GetStatsByAggregationAsync(orgId, cancellationToken);
        }

        var kpis = new DeclarationStatsKpis(
            statusRows.Sum(row => row.Count),
            statusRows.Where(row => row.Status == "Pending").Sum(row => row.Count),
            statusRows.Where(row => row.Status == "Approved").Sum(row => row.Count),
            statusRows.Where(row => row.Status == "Declined").Sum(row => row.Count),
            statusRows.Where(row => row.Status == "Returned").Sum(row => row.Count),
            statusRows.Where(row => row.Status == "Escalated").Sum(row => row.Count),
            statusRows.Sum(row => row.TotalValue));

        var monthMap = new SortedDictionary<string, (long Approved, long Declined)>(StringComparer.Ordinal);
        foreach (var entry in monthlyRows)
        {
            var (approved, declined) = monthMap.TryGetValue(entry.Month, out var existing)
                ? existing
                : (0L, 0L);
            monthMap[entry.Month] = (approved + entry.Approved, declined + entry.Declined);
        }

        var typeMap = new SortedDictionary<string, long>(StringComparer.Ordinal);
        foreach (var entry in typeRows)
        {
            typeMap[entry.Type] = typeMap.TryGetValue(entry.Type, out var count) ? count + entry.Count : entry.Count;
        }

        return new DeclarationStatsResponse(
            kpis,
            monthMap.Select(pair => new ComplianceTrendPoint(pair.Key, pair.Value.Approved, pair.Value.Declined)).ToList(),
            typeMap.Select(pair => new TypeBreakdownItem(pair.Key, pair.Value)).ToList());
    }

    private async Task<List<(string, long, decimal)>?> QueryViewStatusSummaryAsync(
        long? organizationId, CancellationToken cancellationToken)
    {
        var sql = "SELECT \"status\", \"count\", \"totalValue\" FROM \"v_declaration_status_summary\"";
        if (organizationId is not null)
        {
            sql += " WHERE \"organizationId\" = $1";
        }

        await using var command = new NpgsqlCommand(sql, await dataSource.OpenConnectionAsync(cancellationToken));
        await using var _conn = command.Connection;
        if (organizationId is not null)
        {
            command.Parameters.AddWithValue(organizationId.Value);
        }

        var rows = new List<(string, long, decimal)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add((reader.GetString(0), reader.GetInt64(1), reader.GetDecimal(2)));
        }

        return rows;
    }

    private async Task<List<(string, long, long)>?> QueryViewMonthlyAsync(
        long? organizationId, CancellationToken cancellationToken)
    {
        var sql = "SELECT \"month\", \"approved\", \"declined\" FROM \"v_declarations_monthly\"";
        if (organizationId is not null)
        {
            sql += " WHERE \"organizationId\" = $1";
        }

        sql += " ORDER BY \"month\" ASC";
        await using var command = new NpgsqlCommand(sql, await dataSource.OpenConnectionAsync(cancellationToken));
        await using var _conn = command.Connection;
        if (organizationId is not null)
        {
            command.Parameters.AddWithValue(organizationId.Value);
        }

        var rows = new List<(string, long, long)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add((reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
        }

        return rows;
    }

    private async Task<List<(string, long)>?> QueryViewTypeBreakdownAsync(
        long? organizationId, CancellationToken cancellationToken)
    {
        var sql = "SELECT \"type\", \"count\" FROM \"v_declaration_type_breakdown\"";
        if (organizationId is not null)
        {
            sql += " WHERE \"organizationId\" = $1";
        }

        await using var command = new NpgsqlCommand(sql, await dataSource.OpenConnectionAsync(cancellationToken));
        await using var _conn = command.Connection;
        if (organizationId is not null)
        {
            command.Parameters.AddWithValue(organizationId.Value);
        }

        var rows = new List<(string, long)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add((reader.GetString(0), reader.GetInt64(1)));
        }

        return rows;
    }

    private async Task<DeclarationStatsResponse> GetStatsByAggregationAsync(
        long? organizationId, CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        const string countSql = """
            SELECT status, COUNT(*)::bigint, COALESCE(SUM(value), 0) AS total_value
            FROM "Declaration"
            WHERE ($1::bigint IS NULL OR "organizationId" = $1)
            GROUP BY status
            """;
        var statusCounts = new Dictionary<string, long>(StringComparer.Ordinal);
        decimal totalValue = 0m;
        await using (var command = new NpgsqlCommand(countSql, connection))
        {
            command.Parameters.AddWithValue(Db.BigInt(organizationId));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                statusCounts[reader.GetString(0)] = reader.GetInt64(1);
                totalValue += reader.GetDecimal(2);
            }
        }

        const string monthlySql = """
            SELECT to_char(date_trunc('month', "eventDate"), 'YYYY-MM') AS month,
                   COUNT(*) FILTER (WHERE status = 'Approved')::bigint AS approved,
                   COUNT(*) FILTER (WHERE status = 'Declined')::bigint AS declined
            FROM "Declaration"
            WHERE "eventDate" IS NOT NULL AND ($1::bigint IS NULL OR "organizationId" = $1)
            GROUP BY date_trunc('month', "eventDate")
            ORDER BY month ASC
            """;
        var trend = new List<ComplianceTrendPoint>();
        await using (var command = new NpgsqlCommand(monthlySql, connection))
        {
            command.Parameters.AddWithValue(Db.BigInt(organizationId));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                trend.Add(new ComplianceTrendPoint(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
            }
        }

        const string typeSql = """
            SELECT type, COUNT(*)::bigint
            FROM "Declaration"
            WHERE ($1::bigint IS NULL OR "organizationId" = $1)
            GROUP BY type
            """;
        var types = new List<TypeBreakdownItem>();
        await using (var command = new NpgsqlCommand(typeSql, connection))
        {
            command.Parameters.AddWithValue(Db.BigInt(organizationId));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                types.Add(new TypeBreakdownItem(reader.GetString(0), reader.GetInt64(1)));
            }
        }

        long GetCount(string status) => statusCounts.TryGetValue(status, out var value) ? value : 0L;
        var kpis = new DeclarationStatsKpis(
            statusCounts.Values.Sum(),
            GetCount("Pending"),
            GetCount("Approved"),
            GetCount("Declined"),
            GetCount("Returned"),
            GetCount("Escalated"),
            totalValue);

        return new DeclarationStatsResponse(kpis, trend, types);
    }

    // ---------- GET /api/declarations/:id ----------

    public async Task<DeclarationDetailResponse?> GetDetailAsync(
        CurrentUser caller, string publicId, CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        DeclarationRow? row;
        await using (var command = new NpgsqlCommand(FullLoadSql, connection))
        {
            command.Parameters.AddWithValue(publicId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            row = await reader.ReadAsync(cancellationToken) ? ReadRow(reader) : null;
        }

        if (row is null)
        {
            throw DomainException.NotFound("declaration_not_found", "Declaration not found");
        }

        var assignedConfiguredHrApprover =
            ConfiguredHrApproverAccess.IsConfiguredApprover(caller, hrApproverEmployeeCode) &&
            await ConfiguredHrApproverAccess.IsAssignedToHrStepAsync(
                connection, row.Pk, caller.Id, cancellationToken);
        RequireReadAccess(caller, row, row.SnapshotDepartment ?? "", assignedConfiguredHrApprover);

        var showIdentityFields = UserAccessPolicy.IsAdmin(caller) || UserAccessPolicy.IsApprover(caller);
        var steps = await LoadStepsAsync(connection, row.Pk, showIdentityFields, cancellationToken);
        var files = await LoadFilesAsync(connection, row.Pk, cancellationToken);
        return new DeclarationDetailResponse(MapResponse(row, files), steps);
    }

    /// <summary>Loads workflow steps ordered by step order. Admin/approver
    /// receive the full shape; other roles receive a reduced shape without
    /// assignee/decider identity fields (plan §Declaration response DTO).</summary>
    internal async Task<List<object>> LoadStepsAsync(
        NpgsqlConnection connection, long declarationPk, bool includeIdentity, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT "stepOrder", role, label, status, decision, notes, "decidedAt",
                   "assigneeId", "assigneeName", "decidedById", "decidedByName"
            FROM "WorkflowInstanceStep"
            WHERE "declarationPk" = $1
            ORDER BY "stepOrder" ASC
            """;
        var steps = new List<object>();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(declarationPk);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var status = reader.GetString(3);
            var decidedAt = Db.GetNullableDateTime(reader, 6);
            var decidedAtIso = ToIsoTimestamp(decidedAt);
            if (includeIdentity)
            {
                steps.Add(new WorkflowStepDto(
                    reader.GetInt32(0),
                    reader.GetString(1),
                    Db.GetNullableInt64(reader, 7),
                    Db.GetNullableString(reader, 8) ?? "",
                    reader.GetString(2),
                    status,
                    Db.GetNullableString(reader, 4),
                    status == "approved" ? decidedAtIso : null,
                    Db.GetNullableString(reader, 5) ?? "",
                    decidedAtIso,
                    Db.GetNullableInt64(reader, 9),
                    Db.GetNullableString(reader, 10)));
            }
            else
            {
                steps.Add(new WorkflowStepMaskedDto(
                    reader.GetInt32(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    status,
                    Db.GetNullableString(reader, 4),
                    Db.GetNullableString(reader, 5) ?? "",
                    decidedAtIso));
            }
        }

        return steps;
    }

    // ---------- GET /api/declarations/:id/audit ----------

    public async Task<IReadOnlyList<DeclarationAuditEventDto>> GetAuditAsync(
        CurrentUser caller, string publicId, CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;

        long? declarationPk = null;
        long? organizationId = null;
        string? snapshotDepartment = null;
        long? declarerUserId = null;
        await using (var command = new NpgsqlCommand(
            """
            SELECT d."declarationPk", d."organizationId", d."declarerUserId",
                   s."department"
            FROM "Declaration" d
            LEFT JOIN "DeclarationSnapshot" s ON s."declarationPk" = d."declarationPk"
            WHERE d.id = $1
            """, connection))
        {
            command.Parameters.AddWithValue(publicId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                declarationPk = reader.GetInt64(0);
                organizationId = Db.GetNullableInt64(reader, 1);
                declarerUserId = Db.GetNullableInt64(reader, 2);
                snapshotDepartment = Db.GetNullableString(reader, 3);
            }
        }

        const string retainedSql = """
            SELECT id, action, "changedFields", "oldValues", "newValues",
                   "actorUserId", "actorName", "createdAt"
            FROM "DeclarationAuditEvent"
            WHERE "declarationId" = $1
            ORDER BY "createdAt" ASC, id ASC
            """;
        if (declarationPk is null)
        {
            if (!UserAccessPolicy.IsAdmin(caller))
            {
                throw DomainException.NotFound("declaration_not_found", "Declaration not found");
            }

            // Audit rows intentionally survive declaration deletion; admin
            // can retrieve retained history by public ID.
            return await ReadAuditEventsAsync(connection, retainedSql, true, publicId, cancellationToken);
        }

        // Team members are owner-only; organization and line-manager department
        // restrictions apply (plan §6.1 audit row).
        if (UserAccessPolicy.IsTeamMember(caller) && !UserAccessPolicy.IsApprover(caller) && declarerUserId != caller.Id)
        {
            throw DomainException.Forbidden("cannot_view_other_user", "Cannot view another user's declaration");
        }

        var assignedConfiguredHrApprover = declarationPk is not null &&
            ConfiguredHrApproverAccess.IsConfiguredApprover(caller, hrApproverEmployeeCode) &&
            await ConfiguredHrApproverAccess.IsAssignedToHrStepAsync(
                connection, declarationPk.Value, caller.Id, cancellationToken);
        if (DeclarationAccessPolicy.IsOutsideOrganizationScope(caller, organizationId) &&
            !assignedConfiguredHrApprover)
        {
            throw DomainException.Forbidden("cannot_view_other_organization", "Cannot view declaration from another organization");
        }

        if (DeclarationAccessPolicy.IsCrossDepartmentLineManager(caller, snapshotDepartment))
        {
            throw DomainException.Forbidden("outside_department", "Access denied: declaration is outside your department");
        }

        const string eventSql = """
            SELECT id, action, "changedFields", "oldValues", "newValues",
                   "actorUserId", "actorName", "createdAt"
            FROM "DeclarationAuditEvent"
            WHERE "declarationPk" = $1
            ORDER BY "createdAt" ASC, id ASC
            """;
        return await ReadAuditEventsAsync(
            connection, eventSql, false, declarationPk.GetValueOrDefault(), cancellationToken);
    }

    private static async Task<List<DeclarationAuditEventDto>> ReadAuditEventsAsync(
        NpgsqlConnection connection, string sql, bool bindText, object bindValue,
        CancellationToken cancellationToken)
    {
        var events = new List<DeclarationAuditEventDto>();
        await using var command = new NpgsqlCommand(sql, connection);
        if (bindText)
        {
            command.Parameters.AddWithValue((string)bindValue);
        }
        else
        {
            command.Parameters.AddWithValue((long)bindValue);
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            events.Add(new DeclarationAuditEventDto(
                reader.GetInt64(0),
                reader.GetString(1),
                ReadStringArray(reader, 2),
                ReadJsonElement(reader, 3),
                ReadJsonElement(reader, 4),
                Db.GetNullableInt64(reader, 5),
                Db.GetNullableString(reader, 6),
                reader.GetDateTime(7)));
        }

        return events;
    }

    private static IReadOnlyList<string> ReadStringArray(NpgsqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return [];
        }

        return reader.GetFieldValue<string[]>(ordinal);
    }

    private static System.Text.Json.JsonElement? ReadJsonElement(NpgsqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        var json = reader.GetString(ordinal);
        return string.IsNullOrEmpty(json)
            ? null
            : System.Text.Json.JsonDocument.Parse(json).RootElement.Clone();
    }
}
