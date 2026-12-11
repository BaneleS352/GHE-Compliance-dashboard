using Backend.Contracts;
using Backend.Database;
using Backend.Security;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// Declaration edit, delete, submit, and admin status override. Ports the
/// transaction halves of <c>routes/declarations.ts</c>: every mutation locks
/// the declaration row and rechecks mutable state before writing, and stale
/// concurrent edits fail with 409 rather than being overwritten.
/// </summary>
public sealed partial class DeclarationService
{
    private const string FullLoadByPkSql = """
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

    internal async Task<DeclarationRow?> LoadRowByPkAsync(
        NpgsqlConnection connection, long declarationPk, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(FullLoadByPkSql, connection);
        command.Parameters.AddWithValue(declarationPk);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRow(reader) : null;
    }

    private static bool IsCallerSameUser(CurrentUser caller, long? userId) =>
        userId is not null && userId.Value == caller.Id;

    /// <summary>Lock-time scope recheck shared by edit/delete/submit. The
    /// Node implementation rechecks mutable state after locking, so a
    /// controller-level pre-read is never sufficient authorization.</summary>
    private static void RequireMutationAccess(
        CurrentUser caller, DeclarationRow row, string action)
    {
        if (IsCallerSameUser(caller, row.DeclarerUserId) || UserAccessPolicy.IsAdmin(caller))
        {
            return;
        }

        // Node client contract: human-readable denial text, not the code.
        var message = action switch
        {
            "edit" => "Cannot edit another user's declaration",
            "delete" => "Cannot delete another user's declaration",
            "submit" => "Cannot submit another user's declaration",
            _ => "Access denied",
        };
        throw DomainException.Forbidden($"cannot_{action}_other_user", message);
    }

    // ---------- PUT /api/declarations/:id ----------

    public async Task<DeclarationResponse> UpdateAsync(
        CurrentUser caller, string publicId, UpdateDeclarationRequest request,
        CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;

        DeclarationRow? existing;
        await using (var load = new NpgsqlCommand(FullLoadSql, connection))
        {
            load.Parameters.AddWithValue(publicId);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            existing = await reader.ReadAsync(cancellationToken) ? ReadRow(reader) : null;
        }

        if (existing is null)
        {
            throw DomainException.NotFound("declaration_not_found", "Declaration not found");
        }

        if (existing.Status is not ("Draft" or "Returned"))
        {
            throw DomainException.BadRequest("not_editable", "Only drafts or returned declarations can be edited");
        }

        RequireMutationAccess(caller, existing, "edit");
        if (DeclarationAccessPolicy.IsOutsideOrganizationScope(caller, existing.OrganizationId))
        {
            throw DomainException.Forbidden("cannot_edit_other_organization", "Cannot edit declaration from another organization");
        }

        if (DeclarationAccessPolicy.IsCrossDepartmentLineManager(caller, existing.SnapshotDepartment))
        {
            throw DomainException.Forbidden("outside_department", "Access denied: declaration is outside your department");
        }

        // Partial update: absent fields keep their stored values.
        decimal? nextValue = null;
        var valueChanged = false;
        if (request.Value.HasValue)
        {
            var element = request.Value.Value;
            if (element.ValueKind != System.Text.Json.JsonValueKind.Number || !element.TryGetDecimal(out var parsedValue))
            {
                throw DomainException.BadRequest("invalid_request");
            }

            nextValue = parsedValue;
            valueChanged = true;
        }

        // Keep nullable analysis aligned with the partial-update behavior: a
        // missing request value preserves the current value.
        var effectiveValue = nextValue ?? existing.Value;

        if (valueChanged)
        {
            ValidateMoney(effectiveValue);
            var config = await LoadSystemConfigAsync(connection, cancellationToken);
            var maximumValue = config?.Maximum ?? 1_000_000m;
            if (effectiveValue > maximumValue)
            {
                throw DomainException.BadRequest(
                    "maximum_value_exceeded",
                    $"Maximum value exceeded. Please enter an amount of {FormatMaxValue(maximumValue)} or less to continue.");
            }
        }

        // Prevent org spoofing: a non-admin cannot move the declaration.
        long? bodyOrg = request.OrganizationId is { Length: > 0 } && long.TryParse(request.OrganizationId, out var bodyOrgPk)
            ? bodyOrgPk
            : null;
        var orgChanged = request.OrganizationId is not null;
        if (orgChanged && !UserAccessPolicy.IsAdmin(caller))
        {
            var callerOrg = caller.OrganizationId is { Length: > 0 } && long.TryParse(caller.OrganizationId, out var callerOrgPk)
                ? (long?)callerOrgPk
                : null;
            if (callerOrg is null || bodyOrg != callerOrg)
            {
                throw DomainException.Forbidden("cannot_move_organization", "Cannot move declaration to another organization");
            }
        }

        if (orgChanged && bodyOrg is not null)
        {
            await using var orgCheck = new NpgsqlCommand(
                "SELECT 1 FROM \"Organization\" WHERE id = $1", connection);
            orgCheck.Parameters.AddWithValue(bodyOrg.Value);
            if (await orgCheck.ExecuteScalarAsync(cancellationToken) is null)
            {
                throw DomainException.BadRequest("invalid_organization", "Invalid organizationId");
            }
        }

        // Editable via PUT: everything EXCEPT the immutable declarer identity.
        // lineManager snapshot updates are admin-only.
        var priority = existing.Priority;
        if (valueChanged)
        {
            var config = await LoadSystemConfigAsync(connection, cancellationToken);
            priority = DeclarationPriorityPolicy.ForValue(
                effectiveValue, config?.High ?? 1000m, config?.Medium ?? 1000m);
        }

        // Rebuild steps (Returned + value change) inside the declaration-locked
        // transaction, from one rule snapshot serialized against admin rule
        // edits (same FOR SHARE / FOR UPDATE lock order as submission).
        // Node parity: rebuild only when the value actually changed. Rebuilding
        // on an unchanged value would replace the returned step with a pending
        // one, and the later resubmit would then reset already-approved steps.
        var willRebuildSteps = existing.Status == "Returned" && valueChanged && effectiveValue != existing.Value;

        var eventDate = request.Date is not null ? WorkflowService.ParseDateSafe(request.Date) : existing.EventDate;
        var submittedAt = request.Submitted is not null ? WorkflowService.ParseDateSafe(request.Submitted) : existing.SubmittedAt;

        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            if (!await LockDeclarationRowAsync(connection, transaction, existing.Pk, cancellationToken))
            {
                throw DomainException.NotFound("declaration_not_found", "Declaration not found");
            }

            DeclarationRow current;
            await using (var recheck = new NpgsqlCommand(FullLoadByPkSql, connection, transaction))
            {
                recheck.Parameters.AddWithValue(existing.Pk);
                await using var reader = await recheck.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    throw DomainException.NotFound("declaration_not_found", "Declaration not found");
                }

                current = ReadRow(reader);
            }

            if (current.Status is not ("Draft" or "Returned"))
            {
                throw DomainException.BadRequest("not_editable", "Only drafts or returned declarations can be edited");
            }

            if (DeclarationAccessPolicy.IsOutsideOrganizationScope(caller, current.OrganizationId))
            {
                throw DomainException.Forbidden("cannot_edit_other_organization", "Cannot edit declaration from another organization");
            }

            RequireMutationAccess(caller, current, "edit");
            if (DeclarationAccessPolicy.IsCrossDepartmentLineManager(caller, current.SnapshotDepartment))
            {
                throw DomainException.Forbidden("outside_department", "Access denied: declaration is outside your department");
            }

            if (current.UpdatedAt != existing.UpdatedAt)
            {
                throw DomainException.Conflict("stale_write", "Declaration changed while you were editing; reload and retry");
            }

            List<WorkflowService.WorkflowStepModel>? rebuiltSteps = null;
            if (willRebuildSteps)
            {
                if (current.DeclarerUserId is null)
                {
                    throw DomainException.BadRequest(
                        "ownerless_workflow",
                        "Declaration has no linked owner and its workflow cannot be rebuilt");
                }

                var savedSteps = await workflow.ReadWorkflowStepRowsAsync(
                    connection, existing.Pk, cancellationToken, transaction) ?? [];
                var ruleId = await workflow.ResolveRuleIdAsync(
                    connection, nextValue ?? current.Value, cancellationToken, transaction);
                await workflow.LockWorkflowRuleRowAsync(
                    connection, transaction, ruleId, cancellationToken);
                var freshSteps = await workflow.CreateWorkflowStepsAsync(
                    connection, current.DeclarerUserId.Value, nextValue ?? current.Value,
                    cancellationToken, transaction);
                var approvedByRole = savedSteps
                    .Where(step => step.Status == "approved")
                    .ToDictionary(step => step.Role, StringComparer.Ordinal);
                rebuiltSteps = freshSteps
                    .Select(fresh => approvedByRole.TryGetValue(fresh.Role, out var approved)
                        ? approved with
                        {
                            Order = fresh.Order,
                            Label = fresh.Label,
                            ApprovedAt = approved.ApprovedAt,
                        }
                        : fresh)
                    .ToList();
            }

            long? counterpartyId = null;
            if (request.Counterparty is not null)
            {
                counterpartyId = await ResolveCounterpartyIdAsync(
                    connection, transaction, Sanitizer.Strip(request.Counterparty),
                    orgChanged ? bodyOrg : current.OrganizationId,
                    Sanitizer.StripNullable(request.ContactPerson), cancellationToken);
            }

            long? approverId = null;
            var approverChanged = false;
            if (request.ApproverId is not null)
            {
                approverId = ParseNullableNumericId(request.ApproverId);
                if (approverId is not null)
                {
                    await using var approverCheck = new NpgsqlCommand(
                        "SELECT id FROM \"User\" WHERE id = $1", connection, transaction);
                    approverCheck.Parameters.AddWithValue(approverId.Value);
                    if (await approverCheck.ExecuteScalarAsync(cancellationToken) is null)
                    {
                        approverId = null;
                    }
                }

                approverChanged = true;
            }

            long? existingCounterpartyId = null;
            await using (var readCp = new NpgsqlCommand(
                """SELECT "counterpartyId" FROM "Declaration" WHERE "declarationPk" = $1""",
                connection, transaction))
            {
                readCp.Parameters.AddWithValue(existing.Pk);
                var cpRaw = await readCp.ExecuteScalarAsync(cancellationToken);
                existingCounterpartyId = cpRaw is null or DBNull ? null : Convert.ToInt64(cpRaw);
            }

            const string updateSql = """
                UPDATE "Declaration" SET
                    type = $1, value = $2, priority = $3, "organizationId" = $4,
                    "eventDate" = $5, "submittedAt" = $6, "updatedAt" = now(),
                    "counterpartyId" = $7, "currentApproverUserId" = $8
                WHERE "declarationPk" = $9
                """;
            await using (var update = new NpgsqlCommand(updateSql, connection, transaction))
            {
                update.Parameters.AddWithValue(Sanitizer.Strip(request.Type) is { Length: > 0 } type ? type : current.Type);
                update.Parameters.AddWithValue(valueChanged ? effectiveValue : current.Value);
                update.Parameters.AddWithValue(priority);
                update.Parameters.AddWithValue(Db.BigInt(orgChanged ? bodyOrg : current.OrganizationId));
                update.Parameters.AddWithValue(Db.CalendarDate(eventDate));
                update.Parameters.AddWithValue(Db.Timestamp(submittedAt));
                update.Parameters.AddWithValue(Db.BigInt(request.Counterparty is not null ? counterpartyId : existingCounterpartyId));
                // Skip the approver preference when steps are rebuilt below —
                // the rebuilt rows own the approver.
                update.Parameters.AddWithValue(Db.BigInt(approverChanged && !willRebuildSteps ? approverId : current.CurrentApproverUserId));
                update.Parameters.AddWithValue(existing.Pk);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }

            // Self-service identity lock: non-admin callers cannot alter
            // snapshot identity through declaration updates.
            if (request.LineManager is not null && UserAccessPolicy.IsAdmin(caller))
            {
                await CaptureDeclarationSnapshotAsync(
                    connection, transaction, existing.Pk,
                    current.SnapshotDeclarerName ?? "",
                    current.SnapshotEmployeeNumber ?? "",
                    current.SnapshotPositionTitle ?? "",
                    current.SnapshotDepartment ?? "",
                    Sanitizer.StripNullable(request.LineManager),
                    insertOnly: false,
                    cancellationToken);
            }

            var detailChanged =
                request.Description is not null || request.Occasion is not null ||
                request.Relationship is not null || request.ReceivedGiven is not null ||
                request.From is not null || request.ContactPerson is not null ||
                request.BiddingProcess is not null || request.ContractNegotiation is not null ||
                request.Instances is not null || request.PublicOfficial is not null ||
                request.Substantiation is not null;
            if (detailChanged)
            {
                await SyncDeclarationDetailAsync(
                    connection, transaction, existing.Pk,
                    new DetailFields(
                        Sanitizer.Strip(request.Description) is { Length: > 0 } description ? description : current.Description ?? "",
                        Sanitizer.Strip(request.Occasion) is { Length: > 0 } occasion ? occasion : current.Occasion ?? "",
                        Sanitizer.Strip(request.Relationship) is { Length: > 0 } relationship ? relationship : current.Relationship ?? "",
                        Sanitizer.Strip(request.ReceivedGiven) is { Length: > 0 } receivedGiven ? receivedGiven : current.ReceivedGiven ?? "",
                        Sanitizer.Strip(request.From) is { Length: > 0 } from ? from : current.FromField ?? "",
                        Sanitizer.Strip(request.ContactPerson) is { Length: > 0 } contactPerson ? contactPerson : current.ContactPerson ?? "",
                        Sanitizer.Strip(request.BiddingProcess) is { Length: > 0 } biddingProcess ? biddingProcess : current.BiddingProcess ?? "",
                        request.ContractNegotiation is not null ? Sanitizer.StripNullable(request.ContractNegotiation) : current.ContractNegotiation,
                        Sanitizer.Strip(request.Instances) is { Length: > 0 } instances ? instances : current.Instances ?? "",
                        Sanitizer.Strip(request.PublicOfficial) is { Length: > 0 } publicOfficial ? publicOfficial : current.PublicOfficial ?? "",
                        request.Substantiation is not null ? Sanitizer.StripNullable(request.Substantiation) : current.Substantiation),
                    cancellationToken);
            }

            var auditFields = new List<string>();
            if (valueChanged) auditFields.Add("value");
            if (request.Type is not null) auditFields.Add("type");
            if (valueChanged) auditFields.Add("priority");
            if (orgChanged) auditFields.Add("organizationId");
            if (request.Date is not null) auditFields.Add("eventDate");
            if (request.Submitted is not null) auditFields.Add("submittedAt");
            if (request.Counterparty is not null) auditFields.Add("counterpartyId");
            if (approverChanged) auditFields.Add("currentApproverUserId");
            if (request.LineManager is not null && UserAccessPolicy.IsAdmin(caller)) auditFields.Add("snapshot.managerDisplayName");
            if (detailChanged)
            {
                auditFields.AddRange(["description", "occasion", "relationship", "receivedGiven", "fromField", "contactPerson", "biddingProcess", "contractNegotiation", "instances", "publicOfficial", "substantiation"]);
            }

            if (auditFields.Count > 0)
            {
                await DeclarationAuditService.RecordAsync(
                    connection, transaction, existing.Pk, publicId,
                    orgChanged ? bodyOrg : current.OrganizationId,
                    caller.Id, caller.Name, DeclarationAuditService.ActionUpdated,
                    auditFields.Distinct().ToList(),
                    oldValues: new
                    {
                        type = current.Type,
                        value = current.Value,
                        priority = current.Priority,
                        status = current.Status,
                    },
                    newValues: new
                    {
                        type = Sanitizer.Strip(request.Type) is { Length: > 0 } auditType ? auditType : current.Type,
                        value = valueChanged ? effectiveValue : current.Value,
                        priority,
                        organizationId = orgChanged ? bodyOrg : current.OrganizationId,
                    },
                    cancellationToken);
            }

            if (rebuiltSteps is not null)
            {
                var next = rebuiltSteps.FirstOrDefault(step => step.Status == "pending");
                await workflow.WriteWorkflowStepsAsync(
                    connection, transaction, existing.Pk, rebuiltSteps, ruleId: null, updateRule: false, cancellationToken);
                await using var approverUpdate = new NpgsqlCommand(
                    "UPDATE \"Declaration\" SET \"currentApproverUserId\" = $1 WHERE \"declarationPk\" = $2",
                    connection, transaction);
                approverUpdate.Parameters.AddWithValue(Db.BigInt(next?.Assignee));
                approverUpdate.Parameters.AddWithValue(existing.Pk);
                await approverUpdate.ExecuteNonQueryAsync(cancellationToken);

                await DeclarationAuditService.RecordAsync(
                    connection, transaction, existing.Pk, publicId,
                    orgChanged ? bodyOrg : current.OrganizationId,
                    caller.Id, caller.Name, DeclarationAuditService.ActionUpdated,
                    ["workflowSteps", "currentApproverUserId"],
                    oldValues: new { currentApproverUserId = current.CurrentApproverUserId },
                    newValues: new
                    {
                        currentApproverUserId = next?.Assignee,
                        workflowSteps = rebuiltSteps.Select(step => new
                        {
                            order = step.Order,
                            role = step.Role,
                            status = step.Status,
                            assignee = step.Assignee,
                        }),
                    },
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }

        var updated = await LoadRowByPkAsync(connection, existing.Pk, cancellationToken);
        if (updated is null)
        {
            throw DomainException.BadRequest("readback_failed", "Failed to read back the updated declaration");
        }

        return MapResponse(updated, await LoadFilesAsync(connection, existing.Pk, cancellationToken));
    }

    // ---------- DELETE /api/declarations/:id ----------

    public async Task<MessageResponse> DeleteAsync(
        CurrentUser caller, string publicId, CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;

        long? pk;
        await using (var find = new NpgsqlCommand(
            "SELECT \"declarationPk\" FROM \"Declaration\" WHERE id = $1", connection))
        {
            find.Parameters.AddWithValue(publicId);
            pk = await find.ExecuteScalarAsync(cancellationToken) as long?;
        }

        if (pk is null)
        {
            throw DomainException.NotFound("declaration_not_found", "Declaration not found");
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            if (!await LockDeclarationRowAsync(connection, transaction, pk.Value, cancellationToken))
            {
                throw DomainException.NotFound("declaration_not_found", "Declaration not found");
            }

            DeclarationRow current;
            await using (var recheck = new NpgsqlCommand(FullLoadByPkSql, connection, transaction))
            {
                recheck.Parameters.AddWithValue(pk.Value);
                await using var reader = await recheck.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    throw DomainException.NotFound("declaration_not_found", "Declaration not found");
                }

                current = ReadRow(reader);
            }

            if (current.Status != "Draft")
            {
                throw DomainException.BadRequest("not_draft", "Only draft declarations can be deleted");
            }

            RequireMutationAccess(caller, current, "delete");
            if (DeclarationAccessPolicy.IsOutsideOrganizationScope(caller, current.OrganizationId))
            {
                throw DomainException.Forbidden("cannot_delete_other_organization", "Cannot delete declaration from another organization");
            }

            if (DeclarationAccessPolicy.IsCrossDepartmentLineManager(caller, current.SnapshotDepartment))
            {
                throw DomainException.Forbidden("outside_department", "Access denied: declaration is outside your department");
            }

            var storageReferences = new List<string>();
            var fileIds = new List<long>();
            await using (var files = new NpgsqlCommand(
                """
                SELECT f.id, f."storageReference" FROM "DeclarationFile" l
                INNER JOIN "UploadedFile" f ON f.id = l."fileId"
                WHERE l."declarationPk" = $1
                """, connection, transaction))
            {
                files.Parameters.AddWithValue(pk.Value);
                await using var reader = await files.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    fileIds.Add(reader.GetInt64(0));
                    storageReferences.Add(reader.GetString(1));
                }
            }

            if (storageReferences.Any(reference => !AttachmentCleanupQueue.IsAzuriteReference(reference)))
            {
                throw DomainException.Unavailable(
                    "legacy_attachment_reference",
                    "Attachment storage migration required; ask an administrator to migrate existing uploads to Azurite");
            }

            foreach (var reference in storageReferences)
            {
                await AttachmentCleanupQueue.EnqueueAsync(connection, transaction, reference, cancellationToken);
            }

            await DeclarationAuditService.RecordAsync(
                connection, transaction, pk.Value, publicId, current.OrganizationId,
                caller.Id, caller.Name, DeclarationAuditService.ActionDeleted,
                ["declaration"],
                oldValues: new
                {
                    type = current.Type,
                    value = current.Value,
                    status = current.Status,
                    priority = current.Priority,
                },
                newValues: null,
                cancellationToken);

            // One transaction for all database deletes; blob cleanup happens
            // after commit so a storage failure cannot undo the DB delete.
            // Each statement is separate: Npgsql's extended protocol cannot
            // send multiple commands in one parameterized command text.
            foreach (var statement in new[]
            {
                """DELETE FROM "DeclarationFile" WHERE "declarationPk" = $1""",
                """DELETE FROM "WorkflowInstance" WHERE "declarationPk" = $1""",
                """DELETE FROM "WorkflowInstanceStep" WHERE "declarationPk" = $1""",
                """DELETE FROM "DeclarationSnapshot" WHERE "declarationPk" = $1""",
                """DELETE FROM "DeclarationDetail" WHERE "declarationPk" = $1""",
                """DELETE FROM "Declaration" WHERE "declarationPk" = $1""",
            })
            {
                await using var delete = new NpgsqlCommand(statement, connection, transaction);
                delete.Parameters.AddWithValue(pk.Value);
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }

            if (fileIds.Count > 0)
            {
                await using var deleteFiles = new NpgsqlCommand(
                    "DELETE FROM \"UploadedFile\" WHERE id = ANY($1)", connection, transaction);
                deleteFiles.Parameters.AddWithValue(fileIds.ToArray());
                await deleteFiles.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }

        return new MessageResponse("Declaration deleted");
    }

    // ---------- PATCH /api/declarations/:id/submit ----------

    public async Task<DeclarationResponse> SubmitAsync(
        CurrentUser caller, string publicId, CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;

        DeclarationRow? existing;
        long? instanceId;
        await using (var load = new NpgsqlCommand(FullLoadSql, connection))
        {
            load.Parameters.AddWithValue(publicId);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            existing = await reader.ReadAsync(cancellationToken) ? ReadRow(reader) : null;
        }

        if (existing is null)
        {
            throw DomainException.NotFound("declaration_not_found", "Declaration not found");
        }

        await using (var instance = new NpgsqlCommand(
            "SELECT id FROM \"WorkflowInstance\" WHERE \"declarationPk\" = $1", connection))
        {
            instance.Parameters.AddWithValue(existing.Pk);
            instanceId = await instance.ExecuteScalarAsync(cancellationToken) as long?;
        }

        if (existing.Status is not ("Draft" or "Returned"))
        {
            throw DomainException.BadRequest("not_submittable", "Only drafts or returned declarations can be submitted");
        }

        RequireMutationAccess(caller, existing, "submit");
        if (DeclarationAccessPolicy.IsOutsideOrganizationScope(caller, existing.OrganizationId))
        {
            throw DomainException.Forbidden("cannot_submit_other_organization", "Cannot submit declaration from another organization");
        }

        if (existing.DeclarerUserId is null)
        {
            throw DomainException.BadRequest(
                "ownerless_declaration",
                "Declaration has no linked owner and cannot be submitted");
        }

        if (DeclarationAccessPolicy.IsCrossDepartmentLineManager(caller, existing.SnapshotDepartment))
        {
            throw DomainException.Forbidden("outside_department", "Access denied: declaration is outside your department");
        }

        var declarerUserId = existing.DeclarerUserId.Value;

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            if (!await LockDeclarationRowAsync(connection, transaction, existing.Pk, cancellationToken))
            {
                throw DomainException.NotFound("declaration_not_found", "Declaration not found");
            }

            DeclarationRow current;
            await using (var recheck = new NpgsqlCommand(FullLoadByPkSql, connection, transaction))
            {
                recheck.Parameters.AddWithValue(existing.Pk);
                await using var reader = await recheck.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    throw DomainException.NotFound("declaration_not_found", "Declaration not found");
                }

                current = ReadRow(reader);
            }

            if (current.Status is not ("Draft" or "Returned"))
            {
                throw DomainException.BadRequest("not_submittable", "Only drafts or returned declarations can be submitted");
            }

            RequireMutationAccess(caller, current, "submit");
            if (DeclarationAccessPolicy.IsOutsideOrganizationScope(caller, current.OrganizationId))
            {
                throw DomainException.Forbidden("cannot_submit_other_organization", "Cannot submit declaration from another organization");
            }

            if (current.DeclarerUserId is null)
            {
                throw DomainException.BadRequest(
                    "ownerless_declaration",
                    "Declaration has no linked owner and cannot be submitted");
            }

            if (DeclarationAccessPolicy.IsCrossDepartmentLineManager(caller, current.SnapshotDepartment))
            {
                throw DomainException.Forbidden("outside_department", "Access denied: declaration is outside your department");
            }

            // Workflow resolution happens inside the declaration-locked
            // transaction: threshold, producing rule, step definitions, and
            // assignees all come from one snapshot. The FOR SHARE lock on the
            // producing rule row serializes against admin rule edits, so the
            // persisted step rows are always one complete rule version
            // (Phase 6 exit-gate requirement).
            var ruleId = await workflow.ResolveRuleIdAsync(
                connection, current.Value, cancellationToken, transaction);
            await workflow.LockWorkflowRuleRowAsync(
                connection, transaction, ruleId, cancellationToken);

            List<WorkflowService.WorkflowStepModel> steps;
            if (current.Status == "Returned" && instanceId is not null)
            {
                var savedSteps = await workflow.ReadWorkflowStepRowsAsync(
                    connection, existing.Pk, cancellationToken, transaction) ?? [];
                var freshSteps = await workflow.CreateWorkflowStepsAsync(
                    connection, declarerUserId, current.Value, cancellationToken, transaction);
                if (savedSteps.Any(step => step.Status == "returned"))
                {
                    // Rebuild from the current value so a returned low-value
                    // declaration that becomes high-value gains the HR step.
                    var approvedByRole = savedSteps
                        .Where(step => step.Status == "approved")
                        .ToDictionary(step => step.Role, StringComparer.Ordinal);
                    steps = freshSteps
                        .Select(fresh => approvedByRole.TryGetValue(fresh.Role, out var approved)
                            ? approved with { Order = fresh.Order, Label = fresh.Label, ApprovedAt = approved.ApprovedAt }
                            : fresh)
                        .ToList();
                }
                else
                {
                    steps = freshSteps;
                }
            }
            else
            {
                steps = await workflow.CreateWorkflowStepsAsync(
                    connection, declarerUserId, current.Value, cancellationToken, transaction);
            }

            var nextApprover = steps.FirstOrDefault(step => step.Status == "pending");
            var approverIdValue = nextApprover?.Assignee ?? current.CurrentApproverUserId;
            long? submitApproverUser = null;
            if (approverIdValue is not null)
            {
                await using var approverCheck = new NpgsqlCommand(
                    "SELECT id FROM \"User\" WHERE id = $1", connection, transaction);
                approverCheck.Parameters.AddWithValue(approverIdValue.Value);
                submitApproverUser = await approverCheck.ExecuteScalarAsync(cancellationToken) as long?;
            }

            // Reject stale state: never submit stale value/identity/snapshot
            // data over a concurrent edit.
            if (current.UpdatedAt != existing.UpdatedAt)
            {
                throw DomainException.Conflict("stale_write", "Declaration changed while it was being submitted; reload and retry");
            }

            await using (var update = new NpgsqlCommand(
                "UPDATE \"Declaration\" SET status = 'Pending', \"currentApproverUserId\" = $1, \"updatedAt\" = now() WHERE \"declarationPk\" = $2",
                connection, transaction))
            {
                update.Parameters.AddWithValue(Db.BigInt(submitApproverUser));
                update.Parameters.AddWithValue(existing.Pk);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }

            await workflow.WriteWorkflowStepsAsync(
                connection, transaction, existing.Pk, steps, ruleId, updateRule: true, cancellationToken);

            // Re-freeze the snapshot on submit (upsert keeps first capture).
            await CaptureDeclarationSnapshotAsync(
                connection, transaction, existing.Pk,
                current.SnapshotDeclarerName ?? "",
                current.SnapshotEmployeeNumber ?? "",
                current.SnapshotPositionTitle ?? "",
                current.SnapshotDepartment ?? "",
                current.SnapshotManagerDisplayName,
                insertOnly: false,
                cancellationToken);

            await DeclarationAuditService.RecordAsync(
                connection, transaction, existing.Pk, publicId, current.OrganizationId,
                caller.Id, caller.Name, DeclarationAuditService.ActionSubmitted,
                ["status", "currentApproverUserId", "workflowSteps"],
                oldValues: new
                {
                    status = current.Status,
                    currentApproverUserId = current.CurrentApproverUserId,
                },
                newValues: new
                {
                    status = "Pending",
                    currentApproverUserId = submitApproverUser,
                    workflowSteps = steps.Select(step => new
                    {
                        order = step.Order,
                        role = step.Role,
                        status = step.Status,
                        assignee = step.Assignee,
                    }),
                },
                cancellationToken);

            if (nextApprover is { Assignee: not null } pendingStep)
            {
                // Find the persisted pending step row for the dedupe key.
                await using var stepRow = new NpgsqlCommand(
                    """
                    SELECT id FROM "WorkflowInstanceStep"
                    WHERE "declarationPk" = $1 AND "stepOrder" = $2 AND status = 'pending' AND "assigneeId" = $3
                    LIMIT 1
                    """, connection, transaction);
                stepRow.Parameters.AddWithValue(existing.Pk);
                stepRow.Parameters.AddWithValue(pendingStep.Order);
                stepRow.Parameters.AddWithValue(pendingStep.Assignee.Value);
                if (await stepRow.ExecuteScalarAsync(cancellationToken) is long pendingStepId)
                {
                    var notificationEvent = pendingStep.Role == "hr"
                        ? NotificationService.EventHrApproval
                        : NotificationService.EventManagerApproval;
                    await notifications.QueueNotificationSafelyAsync(
                        connection, transaction, notificationEvent, publicId,
                        pendingStep.Assignee.Value,
                        NotificationService.NotificationDedupeKey(notificationEvent, publicId, pendingStepId, pendingStep.Assignee.Value),
                        cancellationToken: cancellationToken);
                }
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }

        var submitted = await LoadRowByPkAsync(connection, existing.Pk, cancellationToken);
        if (submitted is null)
        {
            throw DomainException.BadRequest("readback_failed", "Failed to read back the submitted declaration");
        }

        return MapResponse(submitted, await LoadFilesAsync(connection, existing.Pk, cancellationToken));
    }

    // ---------- PATCH /api/declarations/:id/status (admin override) ----------

    public async Task<DeclarationResponse> OverrideStatusAsync(
        CurrentUser caller, string publicId, string status, CancellationToken cancellationToken)
    {
        UserAccessPolicy.RequireAdmin(caller);
        if (!ValidStatuses.Contains(status, StringComparer.Ordinal))
        {
            throw DomainException.BadRequest(
                "invalid_status",
                $"Invalid status. Must be one of: {string.Join(", ", ValidStatuses)}");
        }

        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        var pk = await GetDeclarationPkAsync(connection, publicId, cancellationToken);
        if (pk is null)
        {
            throw DomainException.NotFound("declaration_not_found", "Declaration not found");
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            if (!await LockDeclarationRowAsync(connection, transaction, pk.Value, cancellationToken))
            {
                throw DomainException.NotFound("declaration_not_found", "Declaration not found");
            }

            DeclarationRow existing;
            await using (var recheck = new NpgsqlCommand(FullLoadByPkSql, connection, transaction))
            {
                recheck.Parameters.AddWithValue(pk.Value);
                await using var reader = await recheck.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    throw DomainException.NotFound("declaration_not_found", "Declaration not found");
                }

                existing = ReadRow(reader);
            }

            long? instanceId;
            await using (var instanceCommand = new NpgsqlCommand(
                "SELECT id FROM \"WorkflowInstance\" WHERE \"declarationPk\" = $1", connection, transaction))
            {
                instanceCommand.Parameters.AddWithValue(pk.Value);
                instanceId = await instanceCommand.ExecuteScalarAsync(cancellationToken) as long?;
            }

            var steps = instanceId is not null
                ? await workflow.ReadWorkflowStepRowsAsync(
                    connection, pk.Value, cancellationToken, transaction) ?? []
                : [];
            var hasPendingStep = steps.Any(step => step.Status == "pending");
            var hasActionablePendingStep = steps.Any(step =>
                step.Status == "pending" &&
                !steps.Any(prior =>
                    prior.Order < step.Order &&
                    prior.Status is not ("approved" or "skipped")));

            if (status == "Draft" && instanceId is not null)
            {
                throw DomainException.BadRequest(
                    "draft_with_workflow",
                    "Cannot reset a declaration with workflow history to Draft; use the workflow return action");
            }

            if (status == "Pending" && (instanceId is null || !hasActionablePendingStep))
            {
                throw DomainException.BadRequest(
                    "pending_without_step",
                    "Cannot set Pending without an outstanding workflow approval step");
            }

            if (status == "Returned" && hasActionablePendingStep)
            {
                throw DomainException.BadRequest(
                    "returned_with_pending_step",
                    "Cannot return a declaration while an approval step is pending; use the workflow return decision");
            }

            if (status is "Approved" or "Declined")
            {
                if (instanceId is null)
                {
                    throw DomainException.BadRequest(
                        "terminal_without_workflow",
                        "Cannot approve/decline a declaration with no workflow instance");
                }

                if (hasPendingStep)
                {
                    throw DomainException.BadRequest(
                        "terminal_with_pending_step",
                        "Cannot approve/decline — pending approval step still exists");
                }

                // A terminal override needs decided workflow evidence:
                // all-skipped (or empty) steps would desync the declaration.
                var decided = steps.Any(step => step.Status is not ("pending" or "skipped"));
                if (!decided)
                {
                    throw DomainException.BadRequest(
                        "terminal_without_decision",
                        "Cannot approve/decline — no decided workflow step exists");
                }
            }

            await using (var update = new NpgsqlCommand(
                "UPDATE \"Declaration\" SET status = $1 WHERE \"declarationPk\" = $2", connection, transaction))
            {
                update.Parameters.AddWithValue(status);
                update.Parameters.AddWithValue(pk.Value);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }

            await DeclarationAuditService.RecordAsync(
                connection, transaction, pk.Value, publicId, existing.OrganizationId,
                caller.Id, caller.Name, DeclarationAuditService.ActionStatusOverridden,
                ["status"],
                oldValues: new { status = existing.Status },
                newValues: new { status },
                cancellationToken);

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }

        var updated = await LoadRowByPkAsync(connection, pk.Value, cancellationToken);
        if (updated is null)
        {
            throw DomainException.BadRequest("readback_failed", "Failed to read back the updated declaration");
        }

        return MapResponse(updated, await LoadFilesAsync(connection, pk.Value, cancellationToken));
    }
}
