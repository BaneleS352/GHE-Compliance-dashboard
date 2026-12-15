using Backend.Contracts;
using Backend.Database;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// Workflow step infrastructure ported from <c>services/workflowService.ts</c>
/// and <c>services/normalization.ts</c>. Relational step rows are the only
/// workflow state — no JSON fallback exists.
/// </summary>
public sealed partial class WorkflowService
{
    private readonly NpgsqlDataSource dataSource;
    private readonly string? hrApproverEmployeeCode;

    public WorkflowService(NpgsqlDataSource dataSource, IConfiguration? configuration = null)
    {
        this.dataSource = dataSource;
        hrApproverEmployeeCode = configuration?[Backend.Configuration.AppSettings.HrApproverEmployeeCode]?.Trim();
    }

    internal sealed record WorkflowStepModel(
        int Order,
        string Role,
        long? Assignee,
        string AssigneeName,
        string Label,
        string Status,
        string? Decision,
        string? ApprovedAt,
        string Notes,
        string? DecidedAt,
        long? DecidedById,
        string? DecidedByName);

    /// <summary>Exhaustive decision → step-status mapping. Anything not
    /// listed is rejected with 400 at the call site — an unknown decision
    /// must never silently become an approval (fail closed).</summary>
    internal static readonly IReadOnlyDictionary<string, string> DecisionToStepStatus =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["accept"] = "approved",
            ["org"] = "approved",
            ["foundation"] = "approved",
            ["decline"] = "declined",
            ["return"] = "returned",
        };

    /// <summary>Legacy decision defaults used only when no configured values
    /// exist (plan §Workflow approval contract).</summary>
    internal static readonly string[] LegacyDecisions =
    [
        "return", "accept", "org", "foundation", "decline",
    ];

    /// <summary>2-tier workflow: &lt; high → LM only (rule 1), ≥ high → LM + HR
    /// (rule 2). The medium threshold stays stored/API-compatible but does not
    /// route (verified Node behavior, plan §Phase 6).</summary>
    internal static long DetermineRuleId(decimal value, decimal highValueThreshold) =>
        value >= highValueThreshold ? 2L : 1L;

    internal async Task<long> ResolveRuleIdAsync(
        NpgsqlConnection connection, decimal value, CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        const string sql = """
            SELECT "highValueThreshold", "mediumValueThreshold"
            FROM "SystemConfig" WHERE id = 'default'
            """;
        decimal high = 1000m, medium = 1000m;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            high = reader.GetDecimal(0);
            medium = reader.GetDecimal(1);
        }
        else
        {
            throw DomainException.Unavailable("system_config_missing");
        }

        return DetermineRuleId(value, high);
    }

    /// <summary>Serializes submission against rule edits (documented lock
    /// order: submissions take FOR SHARE on the producing rule row inside the
    /// declaration-locked transaction; admin rule edits take FOR UPDATE on
    /// that row and never take the declaration lock — no deadlock cycle).
    /// The submission therefore reads one complete rule version while a
    /// concurrent edit either precedes it or waits for the submission to
    /// commit (Phase 6 exit-gate requirement).</summary>
    internal async Task LockWorkflowRuleRowAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long ruleId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id FROM \"WorkflowRule\" WHERE id = $1 FOR SHARE", connection, transaction);
        command.Parameters.AddWithValue(ruleId);
        await command.ExecuteScalarAsync(cancellationToken);
    }

    /// <summary>Port of Node `createWorkflowSteps`: resolves the producing
    /// rule, step definitions, and assignees (line manager via the
    /// authoritative `User.managerId` FK; HR via organization/global fallback
    /// precedence). Missing/self-assignee steps are marked skipped. When
    /// called inside a transaction (submission/rebuild), every read shares
    /// that transaction snapshot.</summary>
    internal async Task<List<WorkflowStepModel>> CreateWorkflowStepsAsync(
        NpgsqlConnection connection, long employeeId, decimal value, CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        var ruleId = await ResolveRuleIdAsync(connection, value, cancellationToken, transaction);
        const string ruleSql = "SELECT 1 FROM \"WorkflowRule\" WHERE id = $1";
        await using (var ruleCheck = new NpgsqlCommand(ruleSql, connection, transaction))
        {
            ruleCheck.Parameters.AddWithValue(ruleId);
            if (await ruleCheck.ExecuteScalarAsync(cancellationToken) is null)
            {
                throw new InvalidOperationException($"Workflow rule {ruleId} not found");
            }
        }

        const string defsSql = """
            SELECT "order", role, label FROM "WorkflowRuleStep"
            WHERE "ruleId" = $1 ORDER BY "order" ASC
            """;
        var defs = new List<(int Order, string Role, string Label)>();
        await using (var defsCommand = new NpgsqlCommand(defsSql, connection, transaction))
        {
            defsCommand.Parameters.AddWithValue(ruleId);
            await using var reader = await defsCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                defs.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
            }
        }

        if (defs.Count == 0)
        {
            throw new InvalidOperationException($"Corrupt workflow rule steps for rule {ruleId}");
        }

        string? employeeOrganizationId = null;
        long? managerId = null;
        await using (var employee = new NpgsqlCommand(
            "SELECT \"organizationId\", \"managerId\" FROM \"User\" WHERE id = $1", connection, transaction))
        {
            employee.Parameters.AddWithValue(employeeId);
            await using var reader = await employee.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException("Employee not found");
            }

            employeeOrganizationId = Db.GetNullableInt64(reader, 0)?.ToString(System.Globalization.CultureInfo.InvariantCulture);
            managerId = Db.GetNullableInt64(reader, 1);
        }

        // A configured employee code takes precedence over department labels
        // and organization heuristics. This supports a central HR approver
        // whose HIS company differs from the declarer's company.
        long? hrUserId = null;
        string hrUserName = "HR";
        long employeeOrgPk = 0;
        var hasEmployeeOrg = !string.IsNullOrWhiteSpace(employeeOrganizationId) &&
            long.TryParse(employeeOrganizationId, out employeeOrgPk);

        if (defs.Any(definition => definition.Role == "hr") &&
            !string.IsNullOrWhiteSpace(hrApproverEmployeeCode))
        {
            await using var configuredHr = new NpgsqlCommand(
                """
                SELECT id, name FROM "User"
                WHERE lower(btrim("teamMemberNumber")) = lower($1)
                  AND role = 'approver' AND "isActive" = true
                ORDER BY id LIMIT 2
                """, connection, transaction);
            configuredHr.Parameters.AddWithValue(hrApproverEmployeeCode);
            await using var reader = await configuredHr.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw DomainException.Unavailable(
                    "hr_approver_unavailable", "The configured HR approver is not an active approver account.");
            }

            hrUserId = reader.GetInt64(0);
            hrUserName = reader.GetString(1);
            if (await reader.ReadAsync(cancellationToken))
            {
                throw DomainException.Unavailable(
                    "hr_approver_ambiguous", "The configured HR approver employee code matches multiple active accounts.");
            }
        }

        // Without an explicit setting, preserve the existing resolution order:
        // same-org HR, global HR, any global approver, then any HR approver.
        const string hrByOrgSql = """
            SELECT u.id, u.name
            FROM "User" u
            LEFT JOIN "Department" d ON d.id = u."departmentId"
            WHERE u.role = 'approver' AND u."organizationId" = $1 AND d.name = 'HR'
            ORDER BY u.id ASC LIMIT 1
            """;
        const string hrGlobalSql = """
            SELECT u.id, u.name
            FROM "User" u
            LEFT JOIN "Department" d ON d.id = u."departmentId"
            WHERE u.role = 'approver' AND u."organizationId" IS NULL AND d.name = 'HR'
            ORDER BY u.id ASC LIMIT 1
            """;
        const string anyGlobalApproverSql = """
            SELECT u.id, u.name
            FROM "User" u
            WHERE u.role = 'approver' AND u."organizationId" IS NULL
            ORDER BY u.id ASC LIMIT 1
            """;
        const string hrAnyOrgSql = """
            SELECT u.id, u.name
            FROM "User" u
            LEFT JOIN "Department" d ON d.id = u."departmentId"
            WHERE u.role = 'approver' AND d.name = 'HR'
            ORDER BY u.id ASC LIMIT 1
            """;

        async Task<(long? Id, string Name)> TryFirstAsync(string sql, object? parameter)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            if (parameter is not null)
            {
                command.Parameters.AddWithValue(parameter);
            }

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken)
                ? ((long? Id, string Name))(reader.GetInt64(0), reader.GetString(1))
                : ((long? Id, string Name))(null, "HR");
        }

        if (hrUserId is null && hasEmployeeOrg)
        {
            (hrUserId, hrUserName) = await TryFirstAsync(hrByOrgSql, employeeOrgPk);
        }

        if (hrUserId is null && string.IsNullOrWhiteSpace(hrApproverEmployeeCode))
        {
            (hrUserId, hrUserName) = await TryFirstAsync(hrGlobalSql, null);
        }

        if (hrUserId is null && string.IsNullOrWhiteSpace(hrApproverEmployeeCode))
        {
            (hrUserId, hrUserName) = await TryFirstAsync(anyGlobalApproverSql, null);
        }

        if (hrUserId is null && string.IsNullOrWhiteSpace(hrApproverEmployeeCode))
        {
            (hrUserId, hrUserName) = await TryFirstAsync(hrAnyOrgSql, null);
        }

        var steps = new List<WorkflowStepModel>();
        foreach (var def in defs)
        {
            long? assigneeId = null;
            var assigneeName = "";
            var isStale = false;

            if (def.Role == "lineManager")
            {
                if (managerId is not null)
                {
                    assigneeId = managerId;
                    const string lmSql = "SELECT name FROM \"User\" WHERE id = $1";
                    await using var lmCommand = new NpgsqlCommand(lmSql, connection, transaction);
                    lmCommand.Parameters.AddWithValue(managerId.Value);
                    var lmName = await lmCommand.ExecuteScalarAsync(cancellationToken) as string;
                    if (lmName is null)
                    {
                        isStale = true;
                    }

                    assigneeName = lmName ?? "Unknown";
                }
                else
                {
                    assigneeName = "Unknown";
                }
            }
            else if (def.Role == "hr")
            {
                assigneeId = hrUserId;
                assigneeName = hrUserId is not null ? hrUserName : "HR";
                if (assigneeId is not null && hrUserId is null)
                {
                    isStale = true;
                }
            }

            if (assigneeId is null || isStale || assigneeId == employeeId)
            {
                steps.Add(new WorkflowStepModel(
                    def.Order, def.Role, assigneeId, assigneeName, def.Label,
                    "skipped", null, null,
                    assigneeId is null ? "No assignee found - step skipped" : "Self-approval - step skipped",
                    null, null, null));
                continue;
            }

            steps.Add(new WorkflowStepModel(
                def.Order, def.Role, assigneeId, assigneeName, def.Label,
                "pending", null, null, "", null, null, null));
        }

        return steps;
    }

    /// <summary>Port of Node `readWorkflowStepRows`/`rowToStep`. Returns null
    /// when the declaration has no step rows.</summary>
    internal async Task<List<WorkflowStepModel>?> ReadWorkflowStepRowsAsync(
        NpgsqlConnection connection, long declarationPk, CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        const string sql = """
            SELECT "stepOrder", role, label, "assigneeId", "assigneeName", status,
                   decision, notes, "decidedAt", "decidedById", "decidedByName"
            FROM "WorkflowInstanceStep"
            WHERE "declarationPk" = $1
            ORDER BY "stepOrder" ASC
            """;
        var steps = new List<WorkflowStepModel>();
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue(declarationPk);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var status = reader.GetString(5);
            var decidedAt = Db.GetNullableDateTime(reader, 8);
            var decidedAtIso = DeclarationService.ToIsoTimestamp(decidedAt);
            steps.Add(new WorkflowStepModel(
                reader.GetInt32(0),
                reader.GetString(1),
                Db.GetNullableInt64(reader, 3),
                Db.GetNullableString(reader, 4) ?? "",
                reader.GetString(2),
                status,
                Db.GetNullableString(reader, 6),
                status == "approved" ? decidedAtIso : null,
                Db.GetNullableString(reader, 7) ?? "",
                decidedAtIso,
                Db.GetNullableInt64(reader, 9),
                Db.GetNullableString(reader, 10)));
        }

        return steps.Count == 0 ? null : steps;
    }

    /// <summary>Port of Node `writeWorkflowStepsTx`: writes the canonical step
    /// array inside the caller's transaction — the WorkflowInstance row
    /// (numeric PK + producing rule) plus the authoritative step rows, with
    /// stale-row cleanup. `ruleId`: pass the producing rule to record it; pass
    /// null to record no rule; omit to leave the recorded rule untouched.</summary>
    internal async Task WriteWorkflowStepsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long declarationPk,
        IReadOnlyList<WorkflowStepModel> steps,
        long? ruleId,
        bool updateRule,
        CancellationToken cancellationToken)
    {
        var validUserIds = new HashSet<long>();
        var referenced = steps
            .SelectMany(step => new[] { step.Assignee, step.DecidedById })
            .Where(id => id is not null)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();
        if (referenced.Count > 0)
        {
            const string userSql = "SELECT id FROM \"User\" WHERE id = ANY($1)";
            await using var userCommand = new NpgsqlCommand(userSql, connection, transaction);
            userCommand.Parameters.AddWithValue(referenced.ToArray());
            await using var reader = await userCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                validUserIds.Add(reader.GetInt64(0));
            }
        }

        long instanceId;
        await using (var findInstance = new NpgsqlCommand(
            "SELECT id FROM \"WorkflowInstance\" WHERE \"declarationPk\" = $1", connection, transaction))
        {
            findInstance.Parameters.AddWithValue(declarationPk);
            var found = await findInstance.ExecuteScalarAsync(cancellationToken);
            if (found is long existingInstanceId)
            {
                instanceId = existingInstanceId;
                if (updateRule)
                {
                    await using var updateRuleCommand = new NpgsqlCommand(
                        "UPDATE \"WorkflowInstance\" SET \"ruleId\" = $1, \"updatedAt\" = now() WHERE id = $2",
                        connection, transaction);
                    updateRuleCommand.Parameters.AddWithValue(Db.BigInt(ruleId));
                    updateRuleCommand.Parameters.AddWithValue(instanceId);
                    await updateRuleCommand.ExecuteNonQueryAsync(cancellationToken);
                }
            }
            else
            {
                await using var createInstance = new NpgsqlCommand(
                    "INSERT INTO \"WorkflowInstance\" (\"declarationPk\", \"ruleId\", \"updatedAt\") VALUES ($1, $2, now()) RETURNING id",
                    connection, transaction);
                createInstance.Parameters.AddWithValue(declarationPk);
                createInstance.Parameters.AddWithValue(Db.BigInt(ruleId));
                instanceId = (long)(await createInstance.ExecuteScalarAsync(cancellationToken))!;
            }
        }

        foreach (var step in steps)
        {
            const string upsertSql = """
                INSERT INTO "WorkflowInstanceStep"
                    ("instanceId", "declarationPk", "stepOrder", role, label, "assigneeId", "assigneeName",
                     status, decision, notes, "decidedAt", "decidedById", "decidedByName", "updatedAt")
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, now())
                ON CONFLICT ("instanceId", "stepOrder") DO UPDATE SET
                    role = EXCLUDED.role, label = EXCLUDED.label,
                    "assigneeId" = EXCLUDED."assigneeId", "assigneeName" = EXCLUDED."assigneeName",
                    status = EXCLUDED.status, decision = EXCLUDED.decision, notes = EXCLUDED.notes,
                    "decidedAt" = EXCLUDED."decidedAt", "decidedById" = EXCLUDED."decidedById",
                    "decidedByName" = EXCLUDED."decidedByName", "updatedAt" = now()
                """;
            await using var upsert = new NpgsqlCommand(upsertSql, connection, transaction);
            upsert.Parameters.AddWithValue(instanceId);
            upsert.Parameters.AddWithValue(declarationPk);
            upsert.Parameters.AddWithValue(step.Order);
            upsert.Parameters.AddWithValue(step.Role);
            upsert.Parameters.AddWithValue(step.Label);
            upsert.Parameters.AddWithValue(Db.BigInt(step.Assignee is not null && validUserIds.Contains(step.Assignee.Value) ? step.Assignee : null));
            upsert.Parameters.AddWithValue(string.IsNullOrEmpty(step.AssigneeName) ? "Unknown" : step.AssigneeName);
            upsert.Parameters.AddWithValue(step.Status);
            upsert.Parameters.AddWithValue(Db.Text(step.Decision));
            upsert.Parameters.AddWithValue(step.Notes ?? "");
            upsert.Parameters.AddWithValue(Db.Timestamp(ParseDateSafe(step.DecidedAt)));
            upsert.Parameters.AddWithValue(Db.BigInt(step.DecidedById is not null && validUserIds.Contains(step.DecidedById.Value) ? step.DecidedById : null));
            upsert.Parameters.AddWithValue(Db.Text(step.DecidedByName));
            await upsert.ExecuteNonQueryAsync(cancellationToken);
        }

        // Stale-row cleanup: remove step orders that are no longer wanted.
        const string staleSql = """
            DELETE FROM "WorkflowInstanceStep"
            WHERE "instanceId" = $1 AND "stepOrder" <> ALL($2)
            """;
        var wantedOrders = steps.Select(step => step.Order).ToArray();
        await using var staleCommand = new NpgsqlCommand(staleSql, connection, transaction);
        staleCommand.Parameters.AddWithValue(instanceId);
        staleCommand.Parameters.AddWithValue(wantedOrders);
        await staleCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Port of Node `parseDateSafe`: accepts YYYY-MM-DD calendar
    /// dates (rejecting impossible ones like 2026-02-30) and ISO strings.</summary>
    internal static DateTime? ParseDateSafe(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (DateTime.TryParseExact(
                trimmed, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var calendarDate))
        {
            return calendarDate;
        }

        if (DateTime.TryParse(
                trimmed, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            return parsed;
        }

        return null;
    }
}
