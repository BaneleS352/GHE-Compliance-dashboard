using Backend.Contracts;
using Backend.Database;
using Backend.Security;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// Report read paths ported from <c>routes/reports.ts</c> +
/// <c>services/reports.ts</c>: admin/approver gate, organization scoping,
/// validated ISO date bounds (reversed bounds are 400), invalid status treated
/// as a no-match filter, and bounded row counts for aggregates and exports.
/// </summary>
public sealed class ReportService(NpgsqlDataSource dataSource)
{
    private const int ExportRowCap = 5000;
    private const int BatchSize = 500;

    private static readonly string[] ValidStatuses =
    [
        "Draft", "Pending", "Approved", "Declined", "Escalated", "Returned",
    ];

    private (DateTime? From, DateTime? To, string? Department, string? Status) ParseFilters(
        string? from, string? to, string? department, string? status)
    {
        DateTime? fromDate = null;
        DateTime? toDate = null;
        if (!string.IsNullOrWhiteSpace(from))
        {
            if (!DateTime.TryParse(from, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var parsedFrom))
            {
                throw DomainException.BadRequest("invalid_date", "Report dates must be valid ISO dates or timestamps.");
            }

            fromDate = parsedFrom;
        }

        if (!string.IsNullOrWhiteSpace(to))
        {
            if (!DateTime.TryParse(to, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var parsedTo))
            {
                throw DomainException.BadRequest("invalid_date", "Report dates must be valid ISO dates or timestamps.");
            }

            toDate = parsedTo;
            if (System.Text.RegularExpressions.Regex.IsMatch(to.Trim(), @"^\d{4}-\d{2}-\d{2}$"))
            {
                toDate = new DateTime(toDate.Value.Year, toDate.Value.Month, toDate.Value.Day, 23, 59, 59, 999, DateTimeKind.Utc)
                    .AddTicks(9999); // 999.9999ms -> end of day
            }
        }

        if (fromDate is not null && toDate is not null && fromDate > toDate)
        {
            throw DomainException.BadRequest("reversed_range", "Report startDate must not be later than endDate.");
        }

        // Invalid status becomes a no-match filter, not an unfiltered report.
        string? statusFilter = status;
        if (!string.IsNullOrWhiteSpace(status) && !ValidStatuses.Contains(status, StringComparer.Ordinal))
        {
            statusFilter = "__no_match__";
        }

        return (fromDate, toDate, Sanitizer.BoundedSearch(department) is { Length: > 0 } dept ? dept : null, statusFilter);
    }

    // Leading/trailing newlines are required: callers concatenate this
    // fragment directly after a SELECT list and before clauses such as
    // GROUP BY / ORDER BY, and a raw string literal has no edge whitespace.
    private const string FilteredWhereSql = """

        FROM "Declaration" d
        LEFT JOIN "DeclarationSnapshot" s ON s."declarationPk" = d."declarationPk"
        LEFT JOIN "Counterparty" cp ON cp.id = d."counterpartyId"
        WHERE 1 = 1
          AND ($1::bigint IS NULL OR d."organizationId" = $1)
          AND ($2::timestamp IS NULL OR d."eventDate" >= $2::timestamp)
          AND ($3::timestamp IS NULL OR d."eventDate" <= $3::timestamp)
          AND ($4::text IS NULL OR s."department" = $4)
          AND ($5::text IS NULL OR d.status = $5)

        """;

    private static NpgsqlCommand BuildFilterCommand(
        NpgsqlConnection connection, string sql, long? orgId,
        DateTime? from, DateTime? to, string? department, string? status)
    {
        var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(Db.BigInt(orgId));
        command.Parameters.AddWithValue(Db.CalendarDate(from));
        command.Parameters.AddWithValue(Db.CalendarDate(to));
        command.Parameters.AddWithValue(Db.Text(department));
        command.Parameters.AddWithValue(Db.Text(status));
        return command;
    }

    // ---------- GET /api/reports/status-breakdown ----------

    public async Task<IReadOnlyDictionary<string, long>> GetStatusBreakdownAsync(
        CurrentUser caller, string? from, string? to, string? department, string? status,
        CancellationToken cancellationToken)
    {
        UserAccessPolicy.RequireAdminOrApprover(caller);
        var (fromDate, toDate, dept, statusFilter) = ParseFilters(from, to, department, status);
        var orgId = ResolveOrg(caller);
        // Node returns Record<string, number>: status name -> declaration count.
        const string sql = """
            SELECT d.status, COUNT(*)::bigint
            """ + FilteredWhereSql + """
            GROUP BY d.status ORDER BY d.status ASC
            """;
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        await using var command = BuildFilterCommand(
            await dataSource.OpenConnectionAsync(cancellationToken), sql, orgId, fromDate, toDate, dept, statusFilter);
        await using var _ = command.Connection;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            counts[reader.GetString(0)] = reader.GetInt64(1);
        }

        return counts;
    }

    // ---------- GET /api/reports/counterparty-concentration ----------

    public async Task<IReadOnlyList<CounterpartyConcentrationRow>> GetCounterpartyConcentrationAsync(
        CurrentUser caller, string? from, string? to, string? department, string? status,
        CancellationToken cancellationToken)
    {
        UserAccessPolicy.RequireAdminOrApprover(caller);
        var (fromDate, toDate, dept, statusFilter) = ParseFilters(from, to, department, status);
        var orgId = ResolveOrg(caller);
        const string sql = """
            SELECT COALESCE(cp.name, '') AS counterparty, COUNT(*)::bigint,
                   COALESCE(SUM(d.value), 0) AS total_value,
                   ROUND(COALESCE(AVG(d.value), 0), 2) AS avg_value
            """ + FilteredWhereSql + """
            GROUP BY cp.name ORDER BY total_value DESC
            """;
        var rows = new List<CounterpartyConcentrationRow>();
        await using var command = BuildFilterCommand(
            await dataSource.OpenConnectionAsync(cancellationToken), sql, orgId, fromDate, toDate, dept, statusFilter);
        await using var _ = command.Connection;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new CounterpartyConcentrationRow(
                reader.GetString(0), reader.GetInt64(1), reader.GetDecimal(2), reader.GetDecimal(3)));
        }

        return rows;
    }

    // ---------- GET /api/reports/sla ----------

    public async Task<IReadOnlyList<SlaSummaryRow>> GetSlaAsync(
        CurrentUser caller, string? from, string? to, string? department, string? status,
        CancellationToken cancellationToken)
    {
        UserAccessPolicy.RequireAdminOrApprover(caller);
        var (fromDate, toDate, dept, statusFilter) = ParseFilters(from, to, department, status);
        var orgId = ResolveOrg(caller);
        const string dayDelta = "EXTRACT(EPOCH FROM (s.\"decidedAt\" - d.\"eventDate\")) / 86400.0";
        var sql = $"""
            SELECT s.role, AVG({dayDelta}) AS avg_days, MIN({dayDelta}) AS min_days,
                   MAX({dayDelta}) AS max_days, COUNT(*)::bigint
            FROM "WorkflowInstanceStep" s
            JOIN "Declaration" d ON d."declarationPk" = s."declarationPk"
            LEFT JOIN "DeclarationSnapshot" snap ON snap."declarationPk" = d."declarationPk"
            WHERE s."decidedAt" IS NOT NULL AND d."eventDate" IS NOT NULL
              AND ($1::bigint IS NULL OR d."organizationId" = $1)
              AND ($2::timestamp IS NULL OR d."eventDate" >= $2::timestamp)
              AND ($3::timestamp IS NULL OR d."eventDate" <= $3::timestamp)
              AND ($4::text IS NULL OR snap."department" = $4)
              AND ($5::text IS NULL OR d.status = $5)
            GROUP BY s.role ORDER BY s.role ASC
            """;
        var rows = new List<SlaSummaryRow>();
        await using var command = BuildFilterCommand(
            await dataSource.OpenConnectionAsync(cancellationToken), sql, orgId, fromDate, toDate, dept, statusFilter);
        await using var _ = command.Connection;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new SlaSummaryRow(
                reader.GetString(0),
                reader.GetDecimal(1), reader.GetDecimal(2), reader.GetDecimal(3),
                reader.GetInt64(4)));
        }

        return rows;
    }

    // ---------- GET /api/reports/high-value ----------

    public async Task<IReadOnlyList<HighValueRow>> GetHighValueAsync(
        CurrentUser caller, string? from, string? to, string? department, string? status,
        CancellationToken cancellationToken)
    {
        UserAccessPolicy.RequireAdminOrApprover(caller);
        var (fromDate, toDate, dept, statusFilter) = ParseFilters(from, to, department, status);
        var orgId = ResolveOrg(caller);

        decimal threshold = 0m;
        await using (var configConn = await dataSource.OpenConnectionAsync(cancellationToken))
        await using (var config = new NpgsqlCommand(
            "SELECT \"highValueThreshold\" FROM \"SystemConfig\" WHERE id = 'default'", configConn))
        {
            var value = await config.ExecuteScalarAsync(cancellationToken);
            threshold = value as decimal? ?? 1000m;
        }

        var sql = """
            SELECT s."declarerName", COALESCE(s."managerDisplayName", ''), s."department",
                   d.type, COALESCE(cp.name, ''), d.value
            """ + FilteredWhereSql + """
              AND d.value >= $6
            ORDER BY s."declarerName" ASC, d.value DESC
            """;

        var groups = new Dictionary<string, HighValueAgg>(StringComparer.Ordinal);
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        await using (var command = BuildFilterCommand(connection, sql, orgId, fromDate, toDate, dept, statusFilter))
        {
            command.Parameters.AddWithValue(threshold);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var employee = Db.GetNullableString(reader, 0) is { Length: > 0 } name ? name : "Unknown";
                var manager = Db.GetNullableString(reader, 1) ?? "";
                var type = reader.GetString(3);
                var supplier = reader.GetString(4) is { Length: > 0 } cp ? cp : "Unknown";
                var amount = reader.GetDecimal(5);

                if (!groups.TryGetValue(employee, out var agg))
                {
                    agg = new HighValueAgg(employee, manager);
                    groups[employee] = agg;
                }

                agg.Count++;
                agg.Total += amount;
                switch (type)
                {
                    case "Gift": agg.Gift += amount; break;
                    case "Hospitality": agg.Hospitality += amount; break;
                    case "Entertainment": agg.Entertainment += amount; break;
                }
                agg.SupplierCounts[supplier] = agg.SupplierCounts.TryGetValue(supplier, out var n) ? n + 1 : 1;
            }
        }

        return groups.Values
            .Select(x => new HighValueRow(
                x.Employee,
                x.LineManager,
                x.Count,
                x.Total,
                x.Count == 0 ? 0 : Math.Round(x.Total / x.Count, 2, MidpointRounding.AwayFromZero),
                x.Gift,
                x.Hospitality,
                x.Entertainment,
                x.SupplierCounts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).FirstOrDefault().Key ?? "Unknown"))
            .OrderByDescending(x => x.TotalValue)
            .ToList();
    }

    private sealed class HighValueAgg(string employee, string lineManager)
    {
        public string Employee { get; } = employee;
        public string LineManager { get; } = lineManager;
        public int Count;
        public decimal Total;
        public decimal Gift;
        public decimal Hospitality;
        public decimal Entertainment;
        public Dictionary<string, int> SupplierCounts { get; } = new(StringComparer.Ordinal);
    }

    // ---------- GET /api/reports/list ----------

    public async Task<IReadOnlyList<ReportListRow>> GetListAsync(
        CurrentUser caller, string? from, string? to, string? department, string? status,
        string? search, int limit, int offset, CancellationToken cancellationToken)
    {
        UserAccessPolicy.RequireAdminOrApprover(caller);
        var (fromDate, toDate, dept, statusFilter) = ParseFilters(from, to, department, status);
        var orgId = ResolveOrg(caller);
        var take = limit == 0 ? 100 : Math.Clamp(limit, 1, 500);
        var skip = Math.Max(offset, 0);
        var boundedSearch = Sanitizer.BoundedSearch(search);

        var sql = """
            SELECT d.id, s."declarerName", s."department", d.type,
                   COALESCE(cp.name, ''), d.value,
                   COALESCE(to_char(d."eventDate", 'YYYY-MM-DD'), ''),
                   COALESCE(to_char(d."submittedAt", 'YYYY-MM-DD'), ''),
                   d.status
            """ + FilteredWhereSql + """
              AND ($6::text IS NULL OR d.id ILIKE $6 OR s."declarerName" ILIKE $6)
            ORDER BY d."submittedAt" DESC NULLS LAST
            LIMIT $7 OFFSET $8
            """;
        var rows = new List<ReportListRow>();
        await using var command = BuildFilterCommand(
            await dataSource.OpenConnectionAsync(cancellationToken), sql, orgId, fromDate, toDate, dept, statusFilter);
        command.Parameters.AddWithValue(boundedSearch.Length > 0 ? $"%{boundedSearch}%" : DBNull.Value);
        command.Parameters.AddWithValue(take);
        command.Parameters.AddWithValue(skip);
        await using var _conn = command.Connection;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new ReportListRow(
                reader.GetString(0),
                Db.GetNullableString(reader, 1) ?? "",
                Db.GetNullableString(reader, 2) ?? "",
                reader.GetString(3),
                reader.GetString(4),
                reader.GetDecimal(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetString(8)));
        }

        return rows;
    }

    // ---------- GET /api/reports/export ----------

    public async Task<ExcelExportResult> ExportAsync(
        CurrentUser caller, string? from, string? to, string? department, string? status,
        string? search, CancellationToken cancellationToken)
    {
        UserAccessPolicy.RequireAdminOrApprover(caller);
        var (fromDate, toDate, dept, statusFilter) = ParseFilters(from, to, department, status);
        var orgId = ResolveOrg(caller);
        var boundedSearch = Sanitizer.BoundedSearch(search);

        // Read at most 5001 rows and reject >5000 with 413 (plan contract).
        var sql = """
            SELECT d.id, s."declarerName", s."department", d.type,
                   COALESCE(cp.name, ''), d.value,
                   COALESCE(to_char(d."eventDate", 'YYYY-MM-DD'), ''),
                   COALESCE(to_char(d."submittedAt", 'YYYY-MM-DD'), ''),
                   d.status
            """ + FilteredWhereSql + """
              AND ($6::text IS NULL OR d.id ILIKE $6 OR s."declarerName" ILIKE $6)
            ORDER BY d."submittedAt" DESC NULLS LAST
            LIMIT $7
            """;
        var rows = new List<ReportListRow>();
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        await using var command = BuildFilterCommand(connection, sql, orgId, fromDate, toDate, dept, statusFilter);
        command.Parameters.AddWithValue(boundedSearch.Length > 0 ? $"%{boundedSearch}%" : DBNull.Value);
        command.Parameters.AddWithValue(ExportRowCap + 1);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new ReportListRow(
                reader.GetString(0),
                Db.GetNullableString(reader, 1) ?? "",
                Db.GetNullableString(reader, 2) ?? "",
                reader.GetString(3),
                reader.GetString(4),
                reader.GetDecimal(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetString(8)));
        }

        if (rows.Count > ExportRowCap)
        {
            throw DomainException.PayloadTooLarge("export_too_large", "Report export exceeds the 5000 declaration limit");
        }

        var workbook = ExcelExportService.BuildDeclarationWorkbook(rows);
        var fileName = $"ghe-declarations-{DateTime.UtcNow:yyyyMMdd}.xlsx";
        return new ExcelExportResult(
            workbook,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            fileName);
    }

    private static long? ResolveOrg(CurrentUser caller) =>
        caller.OrganizationId is { Length: > 0 } orgText && long.TryParse(orgText, out var orgPk)
            ? orgPk
            : null;
}
