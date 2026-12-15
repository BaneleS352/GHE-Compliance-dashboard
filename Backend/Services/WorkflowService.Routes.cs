using Backend.Contracts;
using Backend.Database;
using Backend.Security;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// Workflow queue, timeline, and approval decisions. Port of
/// <c>routes/workflows.ts</c>: database-side queue filtering, role +
/// assignment + self-approval guards, conditional pending-row claim against
/// races, and one transaction for step/declaration/audit/notification writes.
/// </summary>
public sealed partial class WorkflowService
{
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
        WHERE d."declarationPk" = $1
        """;

    private async Task<DeclarationService.DeclarationRow?> LoadRowByPkAsync(
        NpgsqlConnection connection, long declarationPk, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(FullLoadSql, connection);
        command.Parameters.AddWithValue(declarationPk);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? DeclarationService.ReadRow(reader) : null;
    }

    internal static WorkflowStepDto ToDto(WorkflowStepModel step) => new(
        step.Order, step.Role, step.Assignee, step.AssigneeName, step.Label,
        step.Status, step.Decision, step.ApprovedAt, step.Notes,
        step.DecidedAt, step.DecidedById, step.DecidedByName);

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
                fileId, reader.GetString(1), reader.GetInt64(2), reader.GetString(3),
                $"/api/files/{fileId}", reader.GetDateTime(4)));
        }

        return files;
    }

    /// <summary>Authoritative approval queue: the same actionable-step and
    /// organization rules back both the queue records and the total count, so
    /// the dashboard badge and queue list can never disagree. Filtering and
    /// paging happen in PostgreSQL before materialization.</summary>
    public async Task<(IReadOnlyList<WorkflowQueueItemDto> Items, long Total)> FetchActionableQueueAsync(
        CurrentUser caller, int limit, int offset, CancellationToken cancellationToken)
    {
        var take = limit is > 0 ? Math.Min(limit, 100) : 100;
        var skip = Math.Max(offset, 0);
        var isConfiguredHrApprover = ConfiguredHrApproverAccess.IsConfiguredApprover(
            caller, hrApproverEmployeeCode);
        long? orgFilter = caller.OrganizationId is { Length: > 0 } orgText && long.TryParse(orgText, out var orgPk)
            ? orgPk
            : null;

        const string candidateSql = """
            FROM "WorkflowInstanceStep" s
            JOIN "Declaration" d ON d."declarationPk" = s."declarationPk"
            WHERE s.status = 'pending' AND s."assigneeId" = $1
              AND ($2::bigint IS NULL OR d."organizationId" IS NULL OR d."organizationId" = $2
                   OR ($3::boolean = true AND s.role = 'hr'))
              AND NOT EXISTS (
                SELECT 1 FROM "WorkflowInstanceStep" prior
                WHERE prior."instanceId" = s."instanceId"
                  AND prior."stepOrder" < s."stepOrder"
                  AND prior.status NOT IN ('approved', 'skipped')
              )
            """;

        long total;
        var page = new List<(long StepId, long DeclarationPk)>();
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        await using (var countCommand = new NpgsqlCommand($"SELECT COUNT(*)::bigint {candidateSql}", connection))
        {
            countCommand.Parameters.AddWithValue(caller.Id);
            countCommand.Parameters.AddWithValue(Db.BigInt(orgFilter));
            countCommand.Parameters.AddWithValue(isConfiguredHrApprover);
            total = (long)(await countCommand.ExecuteScalarAsync(cancellationToken))!;
        }

        await using (var pageCommand = new NpgsqlCommand(
            $"SELECT s.id, s.\"declarationPk\" {candidateSql} ORDER BY s.\"declarationPk\" ASC, s.\"stepOrder\" ASC LIMIT $4 OFFSET $5",
            connection))
        {
            pageCommand.Parameters.AddWithValue(caller.Id);
            pageCommand.Parameters.AddWithValue(Db.BigInt(orgFilter));
            pageCommand.Parameters.AddWithValue(isConfiguredHrApprover);
            pageCommand.Parameters.AddWithValue(take);
            pageCommand.Parameters.AddWithValue(skip);
            await using var reader = await pageCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                page.Add((reader.GetInt64(0), reader.GetInt64(1)));
            }
        }

        var items = new List<WorkflowQueueItemDto>();
        foreach (var (stepId, declarationPk) in page)
        {
            var row = await LoadRowByPkAsync(connection, declarationPk, cancellationToken);
            if (row is null)
            {
                continue;
            }

            var step = await ReadStepByIdAsync(connection, stepId, cancellationToken);
            if (step is null)
            {
                continue;
            }

            items.Add(new WorkflowQueueItemDto(
                DeclarationService.MapResponse(row, await LoadFilesAsync(connection, declarationPk, cancellationToken)),
                ToDto(step)));
        }

        return (items, total);
    }

    private async Task<WorkflowStepModel?> ReadStepByIdAsync(
        NpgsqlConnection connection, long stepId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT "stepOrder", role, label, "assigneeId", "assigneeName", status,
                   decision, notes, "decidedAt", "decidedById", "decidedByName"
            FROM "WorkflowInstanceStep"
            WHERE id = $1
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(stepId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var status = reader.GetString(5);
        var decidedAt = Db.GetNullableDateTime(reader, 8);
        var decidedAtIso = DeclarationService.ToIsoTimestamp(decidedAt);
        return new WorkflowStepModel(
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
            Db.GetNullableString(reader, 10));
    }

    // ---------- GET /api/workflows/instances/:declarationId ----------

    public async Task<WorkflowTimelineDto> GetTimelineAsync(
        CurrentUser caller, string declarationId, CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;

        long? pk;
        await using (var find = new NpgsqlCommand(
            "SELECT \"declarationPk\" FROM \"Declaration\" WHERE id = $1", connection))
        {
            find.Parameters.AddWithValue(declarationId);
            pk = await find.ExecuteScalarAsync(cancellationToken) as long?;
        }

        if (pk is null)
        {
            throw DomainException.NotFound("workflow_not_found", "Workflow instance not found");
        }

        long? instanceId;
        await using (var instance = new NpgsqlCommand(
            "SELECT id FROM \"WorkflowInstance\" WHERE \"declarationPk\" = $1", connection))
        {
            instance.Parameters.AddWithValue(pk.Value);
            instanceId = await instance.ExecuteScalarAsync(cancellationToken) as long?;
        }

        if (instanceId is null)
        {
            throw DomainException.NotFound("workflow_not_found", "Workflow instance not found");
        }

        var row = await LoadRowByPkAsync(connection, pk.Value, cancellationToken);
        if (row is null)
        {
            throw DomainException.NotFound("workflow_not_found", "Workflow instance not found");
        }

        var steps = await ReadWorkflowStepRowsAsync(connection, pk.Value, cancellationToken) ?? [];
        var isAssignee = steps.Any(step => step.Assignee == caller.Id);
        var isOwner = row.DeclarerUserId == caller.Id;
        var isAssignedHrApprover = ConfiguredHrApproverAccess.IsConfiguredApprover(
                caller, hrApproverEmployeeCode) &&
            steps.Any(step => step.Role == "hr" && step.Assignee == caller.Id);
        if (DeclarationAccessPolicy.IsOutsideOrganizationScope(caller, row.OrganizationId) &&
            !isAssignedHrApprover)
        {
            throw DomainException.Forbidden("cannot_view_other_organization", "Cannot view workflow from another organization");
        }

        if (!UserAccessPolicy.IsAdmin(caller) && !isAssignee && !isOwner)
        {
            throw DomainException.Forbidden("access_denied", "Access denied");
        }

        return new WorkflowTimelineDto(
            declarationId,
            steps.Select(ToDto).ToList());
    }

    // ---------- POST /api/workflows/approve ----------

    public sealed record ApproveRequest(string DeclarationId, string Decision, string? Notes);

    public async Task<ApproveResponse> ApproveAsync(
        CurrentUser caller, ApproveRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.DeclarationId) || string.IsNullOrEmpty(request.Decision))
        {
            throw DomainException.BadRequest("missing_fields", "declarationId and decision are required");
        }

        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;

        // Decision values come from ApprovalOption rows; legacy defaults are
        // used only when no configured values exist (plan §approval contract).
        var configuredValues = new List<string>();
        await using (var options = new NpgsqlCommand(
            "SELECT value FROM \"ApprovalOption\"", connection))
        {
            await using var reader = await options.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                configuredValues.Add(reader.GetString(0));
            }
        }

        var validDecisions = configuredValues.Count > 0 ? configuredValues : [.. LegacyDecisions];
        if (!validDecisions.Contains(request.Decision, StringComparer.Ordinal))
        {
            throw DomainException.BadRequest(
                "invalid_decision",
                $"Invalid decision. Must be one of: {string.Join(", ", validDecisions)}");
        }

        if (!DecisionToStepStatus.TryGetValue(request.Decision, out var newStepStatus))
        {
            throw DomainException.BadRequest(
                "unmapped_decision",
                $"Decision '{request.Decision}' has no workflow mapping");
        }

        long? pk;
        await using (var find = new NpgsqlCommand(
            "SELECT \"declarationPk\" FROM \"Declaration\" WHERE id = $1", connection))
        {
            find.Parameters.AddWithValue(request.DeclarationId);
            pk = await find.ExecuteScalarAsync(cancellationToken) as long?;
        }

        if (pk is null)
        {
            throw DomainException.NotFound("declaration_not_found", "Declaration not found");
        }

        var sanitizedNotes = Sanitizer.Strip(request.Notes ?? "");
        var decidedAt = DateTime.UtcNow;

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            // Serialize authorization and decision state against declaration
            // edits, organization reassignment, deletion, and lifecycle races.
            if (!await LockDeclarationRowAsync(connection, transaction, pk.Value, cancellationToken))
            {
                throw DomainException.NotFound("declaration_not_found", "Declaration not found");
            }

            var declaration = await LoadRowByPkTxAsync(connection, transaction, pk.Value, cancellationToken);
            if (declaration is null)
            {
                throw DomainException.NotFound("declaration_not_found", "Declaration not found");
            }

            if (DeclarationAccessPolicy.IsOutsideOrganizationScope(caller, declaration.OrganizationId) &&
                (!ConfiguredHrApproverAccess.IsConfiguredApprover(caller, hrApproverEmployeeCode) ||
                 !await ConfiguredHrApproverAccess.IsAssignedToHrStepAsync(
                     connection, pk.Value, caller.Id, cancellationToken, transaction)))
            {
                throw DomainException.Forbidden("cannot_approve_other_organization", "Cannot approve declaration from another organization");
            }

            long? instanceId;
            await using (var instance = new NpgsqlCommand(
                "SELECT id FROM \"WorkflowInstance\" WHERE \"declarationPk\" = $1", connection, transaction))
            {
                instance.Parameters.AddWithValue(pk.Value);
                instanceId = await instance.ExecuteScalarAsync(cancellationToken) as long?;
            }

            if (instanceId is null)
            {
                throw DomainException.NotFound("workflow_not_found", "Workflow instance not found");
            }

            if (!UserAccessPolicy.IsAdminOrApprover(caller))
            {
                throw DomainException.Forbidden("not_approver", "Only approvers and admins can approve workflow steps");
            }

            const string rowsSql = """
                SELECT id, "stepOrder", role, label, "assigneeId", "assigneeName", status,
                       decision, notes, "decidedAt", "decidedById", "decidedByName"
                FROM "WorkflowInstanceStep"
                WHERE "instanceId" = $1
                ORDER BY "stepOrder" ASC
                """;
            var steps = new List<(long RowId, WorkflowStepModel Step)>();
            await using (var rows = new NpgsqlCommand(rowsSql, connection, transaction))
            {
                rows.Parameters.AddWithValue(instanceId.Value);
                await using var reader = await rows.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var status = reader.GetString(6);
                    var stepDecidedAt = Db.GetNullableDateTime(reader, 9);
                    var stepDecidedAtIso = DeclarationService.ToIsoTimestamp(stepDecidedAt);
                    steps.Add((reader.GetInt64(0), new WorkflowStepModel(
                        reader.GetInt32(1),
                        reader.GetString(2),
                        Db.GetNullableInt64(reader, 4),
                        Db.GetNullableString(reader, 5) ?? "",
                        reader.GetString(3),
                        status,
                        Db.GetNullableString(reader, 7),
                        status == "approved" ? stepDecidedAtIso : null,
                        Db.GetNullableString(reader, 8) ?? "",
                        stepDecidedAtIso,
                        Db.GetNullableInt64(reader, 10),
                        Db.GetNullableString(reader, 11))));
                }
            }

            var currentStepIndex = steps.FindIndex(entry =>
                entry.Step.Status == "pending" && entry.Step.Assignee == caller.Id);
            if (currentStepIndex == -1)
            {
                throw DomainException.Forbidden("not_assignee", "You do not have a pending approval step for this declaration");
            }

            var (stepRowId, step) = steps[currentStepIndex];

            if (DeclarationAccessPolicy.IsOutsideOrganizationScope(caller, declaration.OrganizationId) &&
                (step.Role != "hr" || !ConfiguredHrApproverAccess.IsConfiguredApprover(
                    caller, hrApproverEmployeeCode)))
            {
                throw DomainException.Forbidden("cannot_approve_other_organization", "Cannot approve declaration from another organization");
            }

            // Self-approval guard.
            if (step.Assignee is not null && declaration.DeclarerUserId is not null && step.Assignee == declaration.DeclarerUserId)
            {
                throw DomainException.Forbidden("self_approval", "Cannot self-approve your own declaration");
            }

            // Step order enforcement.
            var hasPriorUnapproved = steps.Any(entry =>
                entry.Step.Order < step.Order &&
                entry.Step.Status is not ("approved" or "skipped"));
            if (hasPriorUnapproved)
            {
                throw DomainException.Forbidden("step_order", "Earlier steps must be approved first");
            }

            // Conditional claim: under READ COMMITTED, concurrent approvals may
            // both have read pending; this conditional write serializes the
            // winner and makes the loser conflict (409).
            await using (var claim = new NpgsqlCommand(
                """
                UPDATE "WorkflowInstanceStep"
                SET status = $1, decision = $2, notes = $3, "decidedAt" = $4,
                    "decidedById" = $5, "decidedByName" = $6
                WHERE id = $7 AND status = 'pending' AND "assigneeId" = $8
                """, connection, transaction))
            {
                claim.Parameters.AddWithValue(newStepStatus);
                claim.Parameters.AddWithValue(request.Decision);
                claim.Parameters.AddWithValue(sanitizedNotes);
                claim.Parameters.AddWithValue(decidedAt);
                claim.Parameters.AddWithValue(caller.Id);
                claim.Parameters.AddWithValue(caller.Name ?? "");
                claim.Parameters.AddWithValue(stepRowId);
                claim.Parameters.AddWithValue(caller.Id);
                if (await claim.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw DomainException.Conflict("step_claim_lost", "Step has already been processed");
                }
            }

            var decidedStep = step with
            {
                Status = newStepStatus,
                Decision = request.Decision,
                ApprovedAt = newStepStatus == "approved" ? DeclarationService.ToIsoTimestamp(decidedAt) : step.ApprovedAt,
                Notes = sanitizedNotes,
                DecidedAt = DeclarationService.ToIsoTimestamp(decidedAt),
                DecidedById = caller.Id,
                DecidedByName = caller.Name,
            };
            steps[currentStepIndex] = (stepRowId, decidedStep);
            var freshSteps = steps.Select(entry => entry.Step).ToList();

            string newStatus;
            long? nextApproverPk = null;
            if (request.Decision == "decline")
            {
                newStatus = "Declined";
            }
            else if (request.Decision == "return")
            {
                newStatus = "Returned";
            }
            else
            {
                var nextPending = freshSteps.FirstOrDefault(candidate => candidate.Status == "pending");
                newStatus = nextPending is not null ? "Pending" : "Approved";
                nextApproverPk = nextPending?.Assignee;
            }

            var declarationApproverPk = request.Decision == "return"
                ? declaration.DeclarerUserId
                : nextApproverPk ?? declaration.CurrentApproverUserId;
            long? currentApproverUserId = null;
            if (declarationApproverPk is not null)
            {
                await using var approverCheck = new NpgsqlCommand(
                    "SELECT id FROM \"User\" WHERE id = $1", connection, transaction);
                approverCheck.Parameters.AddWithValue(declarationApproverPk.Value);
                currentApproverUserId = await approverCheck.ExecuteScalarAsync(cancellationToken) as long?;
            }

            // Row sync in the SAME transaction. The recorded rule is left
            // untouched — approvals never reselect the rule.
            await WriteWorkflowStepsAsync(
                connection, transaction, pk.Value, freshSteps, ruleId: null, updateRule: false, cancellationToken);
            await using (var update = new NpgsqlCommand(
                "UPDATE \"Declaration\" SET status = $1, \"currentApproverUserId\" = $2, \"updatedAt\" = now() WHERE \"declarationPk\" = $3",
                connection, transaction))
            {
                update.Parameters.AddWithValue(newStatus);
                update.Parameters.AddWithValue(Db.BigInt(currentApproverUserId));
                update.Parameters.AddWithValue(pk.Value);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }

            await DeclarationAuditService.RecordAsync(
                connection, transaction, pk.Value, request.DeclarationId, declaration.OrganizationId,
                caller.Id, caller.Name, "workflow_decision",
                ["workflowSteps", "status", "currentApproverUserId"],
                oldValues: new
                {
                    status = declaration.Status,
                    currentApproverUserId = declaration.CurrentApproverUserId,
                    stepOrder = step.Order,
                    stepStatus = step.Status,
                },
                newValues: new
                {
                    status = newStatus,
                    currentApproverUserId,
                    stepOrder = step.Order,
                    decision = request.Decision,
                    notes = sanitizedNotes,
                    decidedAt = DeclarationService.ToIsoTimestamp(decidedAt),
                },
                cancellationToken);

            (string Event, long RecipientId)? notification = null;
            if (newStatus == "Returned" && declaration.DeclarerUserId is not null)
            {
                notification = (NotificationService.EventDeclarationReturned, declaration.DeclarerUserId.Value);
            }
            else if (newStatus == "Declined" && declaration.DeclarerUserId is not null)
            {
                notification = (NotificationService.EventDeclarationDeclined, declaration.DeclarerUserId.Value);
            }
            else if (newStatus == "Approved" && declaration.DeclarerUserId is not null)
            {
                notification = (NotificationService.EventDeclarationApproved, declaration.DeclarerUserId.Value);
            }
            else
            {
                var nextStep = freshSteps.FirstOrDefault(candidate => candidate.Status == "pending");
                if (nextStep?.Assignee is not null)
                {
                    notification = (
                        nextStep.Role == "hr" ? NotificationService.EventHrApproval : NotificationService.EventManagerApproval,
                        nextStep.Assignee.Value);
                }
            }

            var notifications = new NotificationService(new EnvConfiguration());
            if (notification is not null)
            {
                await notifications.QueueNotificationSafelyAsync(
                    connection, transaction, notification.Value.Event, request.DeclarationId,
                    notification.Value.RecipientId,
                    NotificationService.NotificationDedupeKey(
                        notification.Value.Event, request.DeclarationId, stepRowId, notification.Value.RecipientId),
                    request.Decision,
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return new ApproveResponse(
                request.DeclarationId,
                newStatus,
                ToDto(decidedStep),
                freshSteps.Select(ToDto).ToList());
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<DeclarationService.DeclarationRow?> LoadRowByPkTxAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long declarationPk,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(FullLoadSql, connection, transaction);
        command.Parameters.AddWithValue(declarationPk);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? DeclarationService.ReadRow(reader) : null;
    }

    private static async Task<bool> LockDeclarationRowAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long declarationPk,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT \"declarationPk\" FROM \"Declaration\" WHERE \"declarationPk\" = $1 FOR UPDATE",
            connection, transaction);
        command.Parameters.AddWithValue(declarationPk);
        return await command.ExecuteScalarAsync(cancellationToken) is long;
    }
}
