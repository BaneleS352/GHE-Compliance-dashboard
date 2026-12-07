using Backend.Contracts;
using Backend.Database;
using Backend.Security;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// Admin workflow-rule CRUD ported from <c>routes/admin/workflows.ts</c>:
/// transactional rule/step writes, duplicate-name conflicts, delete guards
/// for the routing rules 1/2 and referenced rules, and pending-role edit
/// guards that fail closed on query errors.
/// </summary>
public sealed class WorkflowRuleService(NpgsqlDataSource dataSource)
{
    private const string ValidRoles = "lineManager,hr";

    // ---------- GET /api/admin/workflows/rules ----------

    public async Task<IReadOnlyList<WorkflowRuleDto>> ListRulesAsync(CancellationToken cancellationToken)
    {
        const string rulesSql = "SELECT id, name, condition, priority FROM \"WorkflowRule\" ORDER BY priority ASC";
        const string stepsSql = """
            SELECT "order", role, label FROM "WorkflowRuleStep"
            WHERE "ruleId" = $1 ORDER BY "order" ASC
            """;
        var rules = new List<WorkflowRuleDto>();
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        var ruleIds = new List<long>();
        await using (var rulesCommand = new NpgsqlCommand(rulesSql, connection))
        {
            await using var reader = await rulesCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                ruleIds.Add(reader.GetInt64(0));
                rules.Add(new WorkflowRuleDto(
                    reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), []));
            }
        }

        for (var index = 0; index < ruleIds.Count; index++)
        {
            var steps = new List<WorkflowRuleStepDto>();
            await using var stepsCommand = new NpgsqlCommand(stepsSql, connection);
            stepsCommand.Parameters.AddWithValue(ruleIds[index]);
            await using var stepsReader = await stepsCommand.ExecuteReaderAsync(cancellationToken);
            while (await stepsReader.ReadAsync(cancellationToken))
            {
                steps.Add(new WorkflowRuleStepDto(stepsReader.GetInt32(0), stepsReader.GetString(1), stepsReader.GetString(2)));
            }

            rules[index] = rules[index] with { Steps = steps };
        }

        return rules;
    }

    // ---------- POST /api/admin/workflows/rules ----------

    public async Task<WorkflowRuleDto> CreateRuleAsync(
        CreateWorkflowRuleRequest request, CancellationToken cancellationToken)
    {
        ValidateRule(request.Name, request.Condition, request.Steps);
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var duplicate = new NpgsqlCommand(
            "SELECT 1 FROM \"WorkflowRule\" WHERE name = $1", connection, transaction))
        {
            duplicate.Parameters.AddWithValue(request.Name);
            if (await duplicate.ExecuteScalarAsync(cancellationToken) is not null)
            {
                throw DomainException.Conflict(
                    "duplicate_rule_name", $"A workflow rule named \"{request.Name}\" already exists");
            }
        }

        long ruleId;
        await using (var create = new NpgsqlCommand(
            """
            INSERT INTO "WorkflowRule" (name, condition, priority, "updatedAt")
            VALUES ($1, $2, $3, now())
            RETURNING id
            """, connection, transaction))
        {
            create.Parameters.AddWithValue(request.Name);
            create.Parameters.AddWithValue(request.Condition);
            create.Parameters.AddWithValue(request.Priority);
            ruleId = (long)(await create.ExecuteScalarAsync(cancellationToken))!;
        }

        // Rows are written in the same transaction: readers never see a rule
        // without its steps.
        await SyncWorkflowRuleStepsAsync(connection, transaction, ruleId, request.Steps, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new WorkflowRuleDto(
            ruleId, request.Name, request.Condition, request.Priority, request.Steps);
    }

    // ---------- PUT /api/admin/workflows/rules/:id ----------

    public async Task<WorkflowRuleDto> UpdateRuleAsync(
        long id, UpdateWorkflowRuleRequest request, CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;

        string? existingName;
        await using (var existing = new NpgsqlCommand(
            "SELECT name FROM \"WorkflowRule\" WHERE id = $1", connection))
        {
            existing.Parameters.AddWithValue(id);
            existingName = await existing.ExecuteScalarAsync(cancellationToken) as string;
        }

        if (existingName is null)
        {
            throw DomainException.NotFound("rule_not_found", "Workflow rule not found");
        }

        if (request.Name is not null && string.IsNullOrWhiteSpace(request.Name))
        {
            throw DomainException.BadRequest("invalid_request", "Invalid request");
        }

        if (request.Steps is not null)
        {
            ValidateStepDefs(request.Steps);
            await EnsureNoPendingRoleConflictAsync(connection, id, request.Steps, cancellationToken);
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // Documented lock order (Phase 6 exit gate): rule edits take FOR
        // UPDATE on the rule row and never take the declaration lock, so a
        // concurrent submission holding FOR SHARE on the same row either
        // precedes this edit or waits for it — never a mixed step snapshot.
        await using (var lockRule = new NpgsqlCommand(
            "SELECT id FROM \"WorkflowRule\" WHERE id = $1 FOR UPDATE", connection, transaction))
        {
            lockRule.Parameters.AddWithValue(id);
            if (await lockRule.ExecuteScalarAsync(cancellationToken) is null)
            {
                throw DomainException.NotFound("rule_not_found", "Workflow rule not found");
            }
        }

        var updates = new List<(string Column, object Value)>();
        if (request.Name is not null) updates.Add(("name", request.Name));
        if (request.Condition is not null) updates.Add(("condition", request.Condition));
        if (request.Priority is not null) updates.Add(("priority", request.Priority));

        if (request.Name is not null && request.Name != existingName)
        {
            await using var duplicate = new NpgsqlCommand(
                "SELECT 1 FROM \"WorkflowRule\" WHERE name = $1 AND id <> $2", connection, transaction);
            duplicate.Parameters.AddWithValue(request.Name);
            duplicate.Parameters.AddWithValue(id);
            if (await duplicate.ExecuteScalarAsync(cancellationToken) is not null)
            {
                throw DomainException.Conflict(
                    "duplicate_rule_name", $"A workflow rule named \"{request.Name}\" already exists");
            }
        }

        long ruleId = id;
        if (updates.Count > 0)
        {
            var setClause = string.Join(", ", updates.Select((update, index) => $"{update.Column} = ${index + 1}"));
            // Prisma @updatedAt parity: every rule update refreshes the timestamp.
            setClause += ", \"updatedAt\" = now()";
            await using var updateCommand = new NpgsqlCommand(
                $"UPDATE \"WorkflowRule\" SET {setClause} WHERE id = ${updates.Count + 1} RETURNING id", connection, transaction);
            foreach (var update in updates)
            {
                updateCommand.Parameters.AddWithValue(update.Value);
            }

            updateCommand.Parameters.AddWithValue(id);
            ruleId = (long)(await updateCommand.ExecuteScalarAsync(cancellationToken))!;
        }

        if (request.Steps is not null)
        {
            await SyncWorkflowRuleStepsAsync(connection, transaction, ruleId, request.Steps, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        const string stepsSql = "SELECT \"order\", role, label FROM \"WorkflowRuleStep\" WHERE \"ruleId\" = $1 ORDER BY \"order\" ASC";
        var steps = new List<WorkflowRuleStepDto>();
        await using (var stepsCommand = new NpgsqlCommand(stepsSql, connection))
        {
            stepsCommand.Parameters.AddWithValue(ruleId);
            await using var reader = await stepsCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                steps.Add(new WorkflowRuleStepDto(reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
            }
        }

        await using (var updated = new NpgsqlCommand(
            "SELECT name, condition, priority FROM \"WorkflowRule\" WHERE id = $1", connection))
        {
            updated.Parameters.AddWithValue(ruleId);
            await using var reader = await updated.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw DomainException.NotFound("rule_not_found", "Workflow rule not found");
            }

            return new WorkflowRuleDto(ruleId, reader.GetString(0), reader.GetString(1), reader.GetInt32(2), steps);
        }
    }

    /// <summary>Guard against stranding in-flight approvals: only roles ADDED
    /// or REMOVED by this edit are checked, and only against instances
    /// produced by THIS rule (plus untracked pre-rule-FK history,
    /// conservatively). A pending-step query failure must abort, never pass.</summary>
    private static async Task EnsureNoPendingRoleConflictAsync(
        NpgsqlConnection connection, long ruleId, IReadOnlyList<WorkflowRuleStepDto> steps,
        CancellationToken cancellationToken)
    {
        var oldRoles = new List<string>();
        await using (var oldDefs = new NpgsqlCommand(
            "SELECT role FROM \"WorkflowRuleStep\" WHERE \"ruleId\" = $1", connection))
        {
            oldDefs.Parameters.AddWithValue(ruleId);
            await using var reader = await oldDefs.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                oldRoles.Add(reader.GetString(0));
            }
        }

        var newRoles = steps.Select(step => step.Role).ToList();
        var changedRoles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var role in newRoles.Where(role => !oldRoles.Contains(role)))
        {
            changedRoles.Add(role);
        }

        foreach (var role in oldRoles.Where(role => role is "lineManager" or "hr" && !newRoles.Contains(role)))
        {
            changedRoles.Add(role);
        }

        foreach (var role in changedRoles)
        {
            var blockingDeclarationId = await FindPendingBlockingDeclarationAsync(
                connection, ruleId, role, cancellationToken);
            if (blockingDeclarationId is not null)
            {
                throw DomainException.BadRequest(
                    "pending_role_conflict",
                    $"Cannot change rule while role \"{role}\" has a pending step in workflow for declaration {blockingDeclarationId}");
            }
        }
    }

    private static async Task<string?> FindPendingBlockingDeclarationAsync(
        NpgsqlConnection connection, long ruleId, string role, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT d.id
            FROM "WorkflowInstanceStep" s
            JOIN "WorkflowInstance" i ON i.id = s."instanceId"
            JOIN "Declaration" d ON d."declarationPk" = s."declarationPk"
            WHERE s.role = $1 AND s.status = 'pending'
              AND (i."ruleId" = $2 OR i."ruleId" IS NULL)
            LIMIT 1
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(role);
        command.Parameters.AddWithValue(ruleId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    // ---------- DELETE /api/admin/workflows/rules/:id ----------

    public async Task<MessageResponse> DeleteRuleAsync(long id, CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;

        await using (var existing = new NpgsqlCommand(
            "SELECT 1 FROM \"WorkflowRule\" WHERE id = $1", connection))
        {
            existing.Parameters.AddWithValue(id);
            if (await existing.ExecuteScalarAsync(cancellationToken) is null)
            {
                throw DomainException.NotFound("rule_not_found", "Workflow rule not found");
            }
        }

        // Submission routing is hardcoded to rules 1 (low) and 2 (high) —
        // deleting either bricks declaration submission org-wide.
        if (id is 1 or 2)
        {
            throw DomainException.BadRequest(
                "protected_rule",
                "Rules 1 and 2 drive submission routing and cannot be deleted; edit them instead");
        }

        await using (var referencing = new NpgsqlCommand(
            "SELECT COUNT(*)::bigint FROM \"WorkflowInstance\" WHERE \"ruleId\" = $1", connection))
        {
            referencing.Parameters.AddWithValue(id);
            var count = (long)(await referencing.ExecuteScalarAsync(cancellationToken))!;
            if (count > 0)
            {
                throw DomainException.BadRequest(
                    "rule_in_use",
                    $"Cannot delete rule with {count} workflow instance(s) referencing it");
            }
        }

        // WorkflowRuleStep cascades with the rule deletion.
        await using var delete = new NpgsqlCommand("DELETE FROM \"WorkflowRule\" WHERE id = $1", connection);
        delete.Parameters.AddWithValue(id);
        await delete.ExecuteNonQueryAsync(cancellationToken);
        return new MessageResponse("Workflow rule deleted");
    }

    private static void ValidateRule(
        string name, string condition, IReadOnlyList<WorkflowRuleStepDto> steps)
    {
        if (string.IsNullOrWhiteSpace(name) ||
            string.IsNullOrWhiteSpace(condition) ||
            steps is not { Count: > 0 })
        {
            throw DomainException.BadRequest("invalid_request", "Invalid request");
        }

        ValidateStepDefs(steps);
    }

    private static void ValidateStepDefs(IReadOnlyList<WorkflowRuleStepDto> steps)
    {
        foreach (var step in steps)
        {
            if (step is null || step.Order < 0 || step.Role is not ("lineManager" or "hr") || string.IsNullOrWhiteSpace(step.Label))
            {
                throw DomainException.BadRequest("invalid_request", "Invalid request");
            }
        }
    }

    /// <summary>Port of `syncWorkflowRuleSteps`: delete-and-replace within the
    /// caller's transaction so readers never see a partial rule.</summary>
    private static async Task SyncWorkflowRuleStepsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long ruleId,
        IReadOnlyList<WorkflowRuleStepDto> steps, CancellationToken cancellationToken)
    {
        await using var delete = new NpgsqlCommand(
            "DELETE FROM \"WorkflowRuleStep\" WHERE \"ruleId\" = $1", connection, transaction);
        delete.Parameters.AddWithValue(ruleId);
        await delete.ExecuteNonQueryAsync(cancellationToken);

        foreach (var step in steps)
        {
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO "WorkflowRuleStep" ("ruleId", "order", role, label)
                VALUES ($1, $2, $3, $4)
                """, connection, transaction);
            insert.Parameters.AddWithValue(ruleId);
            insert.Parameters.AddWithValue(step.Order);
            insert.Parameters.AddWithValue(step.Role);
            insert.Parameters.AddWithValue(step.Label);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
