using Backend.Contracts;
using Backend.Database;
using Backend.Integrations;
using Backend.Security;
using Npgsql;
using System.Globalization;

namespace Backend.Services;

/// <summary>
/// File upload/download/delete ported from <c>routes/files.ts</c>:
/// 10 MiB bound, extension/MIME allow-list plus magic-byte validation
/// (documented hardening: spoofed files are rejected), policy rechecks under
/// the declaration row lock after blob upload, transactional metadata writes,
/// and durable cleanup enqueue after commit.
/// </summary>
public sealed class FileService(
    NpgsqlDataSource dataSource,
    IAttachmentStorage storage,
    IConfiguration? configuration = null)
{
    private const long MaxBytes = 10 * 1024 * 1024;

    private static readonly IReadOnlyDictionary<string, string> AllowedExtensions =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".pdf"] = "application/pdf",
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".png"] = "image/png",
            [".webp"] = "image/webp",
            [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            [".gif"] = "image/gif",
            [".txt"] = "text/plain",
        };

    // ---------- POST /api/files/upload ----------

    public sealed record UploadInput(
        byte[] Content,
        string FileName,
        string DeclaredMimeType,
        string DeclarationId);

    public async Task<DeclarationFileDto> UploadAsync(
        CurrentUser caller, UploadInput input, CancellationToken cancellationToken)
    {
        if (input.Content.Length == 0)
        {
            throw DomainException.BadRequest("missing_file", "A file is required");
        }

        if (input.Content.Length > MaxBytes)
        {
            throw DomainException.PayloadTooLarge("file_too_large", "File exceeds the 10 MiB limit");
        }

        if (string.IsNullOrWhiteSpace(input.DeclarationId))
        {
            throw DomainException.BadRequest("missing_declaration", "declarationId is required");
        }

        var extension = Path.GetExtension(input.FileName);
        if (string.IsNullOrEmpty(extension) ||
            !AllowedExtensions.TryGetValue(extension, out var allowedMime))
        {
            throw DomainException.BadRequest("unsupported_file_type", "Unsupported file extension");
        }

        if (!string.Equals(input.DeclaredMimeType, allowedMime, StringComparison.OrdinalIgnoreCase))
        {
            throw DomainException.BadRequest("unsupported_file_type", "Unsupported file type");
        }

        // Content-signature validation (deliberate hardening over Node's
        // extension/MIME-only check; documented compatibility impact).
        if (!FileSignatureValidator.Matches(extension, input.Content))
        {
            throw DomainException.BadRequest("content_mismatch", "File content does not match its type");
        }

        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;

        long? declarationPk = null;
        long? organizationId = null;
        string? snapshotDepartment = null;
        long? declarerUserId = null;
        string? status = null;
        await using (var load = new NpgsqlCommand(
            """
            SELECT d."declarationPk", d."organizationId", d."declarerUserId", d.status,
                   s."department"
            FROM "Declaration" d
            LEFT JOIN "DeclarationSnapshot" s ON s."declarationPk" = d."declarationPk"
            WHERE d.id = $1
            """, connection))
        {
            load.Parameters.AddWithValue(input.DeclarationId);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                declarationPk = reader.GetInt64(0);
                organizationId = Db.GetNullableInt64(reader, 1);
                declarerUserId = Db.GetNullableInt64(reader, 2);
                status = reader.GetString(3);
                snapshotDepartment = Db.GetNullableString(reader, 4);
            }
        }

        if (declarationPk is null)
        {
            throw DomainException.BadRequest("missing_declaration", "Declaration not found");
        }

        if (status is not ("Draft" or "Returned"))
        {
            throw DomainException.BadRequest("locked_declaration", "Only draft or returned declarations accept evidence");
        }

        // Pre-check scope before uploading the blob. Evidence may be added
        // only by the declaration owner (or an admin), matching the download
        // and delete rules.
        RequireFileScope(
            caller, organizationId, snapshotDepartment, declarerUserId,
            requireOwnerOrAssignee: true, declarationPk: declarationPk.Value);

        // Blob first: if the DB write fails, the blob is deleted or cleanup is
        // durably enqueued (Node contract).
        var storageReference = await storage.UploadAsync(input.Content, cancellationToken);
        try
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            try
            {
                // Row-lock recheck: the declaration can disappear or change
                // state while the blob was uploading.
                await using (var recheck = new NpgsqlCommand(
                    "SELECT status FROM \"Declaration\" WHERE \"declarationPk\" = $1 FOR UPDATE",
                    connection, transaction))
                {
                    recheck.Parameters.AddWithValue(declarationPk.Value);
                    var currentStatus = await recheck.ExecuteScalarAsync(cancellationToken) as string;
                    if (currentStatus is null)
                    {
                        throw DomainException.NotFound("declaration_not_found", "Declaration not found");
                    }

                    if (currentStatus is not ("Draft" or "Returned"))
                    {
                        throw DomainException.BadRequest("locked_declaration", "Only draft or returned declarations accept evidence");
                    }
                }

                long fileId;
                await using (var insertFile = new NpgsqlCommand(
                    """
                    INSERT INTO "UploadedFile" ("originalName", "mimeType", size, "storageReference")
                    VALUES ($1, $2, $3, $4)
                    RETURNING id
                    """, connection, transaction))
                {
                    insertFile.Parameters.AddWithValue(input.FileName);
                    insertFile.Parameters.AddWithValue(input.DeclaredMimeType);
                    insertFile.Parameters.AddWithValue(input.Content.Length);
                    insertFile.Parameters.AddWithValue(storageReference);
                    fileId = (long)(await insertFile.ExecuteScalarAsync(cancellationToken))!;
                }

                await using (var insertLink = new NpgsqlCommand(
                    """
                    INSERT INTO "DeclarationFile" ("declarationPk", "fileId")
                    VALUES ($1, $2)
                    """, connection, transaction))
                {
                    insertLink.Parameters.AddWithValue(declarationPk.Value);
                    insertLink.Parameters.AddWithValue(fileId);
                    await insertLink.ExecuteNonQueryAsync(cancellationToken);
                }

                await using (var audit = new NpgsqlCommand(
                    """
                    INSERT INTO "DeclarationAuditEvent"
                        ("declarationPk", "declarationId", "organizationId", "actorUserId", "actorName",
                         action, "changedFields", "newValues")
                    SELECT d."declarationPk", d.id, d."organizationId", $2, $3,
                           'evidence_added', ARRAY['files']::text[], CAST($4 AS jsonb)
                    FROM "Declaration" d WHERE d."declarationPk" = $1
                    """, connection, transaction))
                {
                    audit.Parameters.AddWithValue(declarationPk.Value);
                    audit.Parameters.AddWithValue(caller.Id);
                    audit.Parameters.AddWithValue(Db.Text(caller.Name));
                    audit.Parameters.AddWithValue(System.Text.Json.JsonSerializer.Serialize(new
                    {
                        files = new[] { new { name = input.FileName, size = input.Content.Length, mimeType = input.DeclaredMimeType } },
                    }));
                    await audit.ExecuteNonQueryAsync(cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);
                return new DeclarationFileDto(
                    fileId, input.FileName, input.Content.Length, input.DeclaredMimeType,
                    $"/api/files/{fileId}", DateTime.UtcNow);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                try
                {
                    await storage.DeleteAsync(storageReference, cancellationToken);
                }
                catch
                {
                    // Orphan blob cleanup is durably retried by the worker.
                    await using var enqueue = new NpgsqlCommand(
                        """
                        INSERT INTO "AttachmentCleanupOutbox" ("storageReference")
                        VALUES ($1)
                        ON CONFLICT ("storageReference") DO NOTHING
                        """, connection);
                    enqueue.Parameters.AddWithValue(storageReference);
                    await enqueue.ExecuteNonQueryAsync(CancellationToken.None);
                }

                throw;
            }
        }
        catch
        {
            // Ensure no orphan blob remains after scope/DB failures outside
            // the transaction body.
            try
            {
                await storage.DeleteAsync(storageReference, cancellationToken);
            }
            catch
            {
                // Ignore: the cleanup worker reconciles leftovers.
            }

            throw;
        }
    }

    // ---------- GET /api/files/:id ----------

    public async Task<FileDownloadResult?> DownloadAsync(
        CurrentUser caller, long fileId, CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;

        string? originalName;
        string? mimeType;
        string? storageReference;
        long? declarationPk;
        long? organizationId;
        long? declarerUserId;
        string? snapshotDepartment;
        await using (var load = new NpgsqlCommand(
            """
            SELECT f."originalName", f."mimeType", f."storageReference",
                   d."declarationPk", d."organizationId", d."declarerUserId", s."department"
            FROM "UploadedFile" f
            LEFT JOIN "DeclarationFile" l ON l."fileId" = f.id
            LEFT JOIN "Declaration" d ON d."declarationPk" = l."declarationPk"
            LEFT JOIN "DeclarationSnapshot" s ON s."declarationPk" = d."declarationPk"
            WHERE f.id = $1
            """, connection))
        {
            load.Parameters.AddWithValue(fileId);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            originalName = Db.GetNullableString(reader, 0);
            mimeType = Db.GetNullableString(reader, 1);
            storageReference = Db.GetNullableString(reader, 2);
            declarationPk = Db.GetNullableInt64(reader, 3);
            organizationId = Db.GetNullableInt64(reader, 4);
            declarerUserId = Db.GetNullableInt64(reader, 5);
            snapshotDepartment = Db.GetNullableString(reader, 6);
        }

        // Orphaned files (missing declaration join) are admin-quarantined.
        if (declarationPk is null && !UserAccessPolicy.IsAdmin(caller))
        {
            throw DomainException.Forbidden("orphaned_file", "Access denied");
        }

        if (declarationPk is not null)
        {
            var assignedHrApprover = ConfiguredHrApproverAccess.IsConfiguredApprover(
                    caller, configuration?[Backend.Configuration.AppSettings.HrApproverEmployeeCode]) &&
                await ConfiguredHrApproverAccess.IsAssignedToHrStepAsync(
                    connection, declarationPk.Value, caller.Id, cancellationToken);
            var isAssignedApprover = await IsAssignedToWorkflowStepAsync(
                connection, declarationPk.Value, caller.Id, cancellationToken);
            RequireFileScope(caller, organizationId, snapshotDepartment, declarerUserId,
                requireOwnerOrAssignee: true, declarationPk: declarationPk,
                isAssignedApprover: isAssignedApprover, allowCrossOrgHr: assignedHrApprover);
        }

        if (!AttachmentCleanupQueue.IsAzuriteReference(storageReference))
        {
            throw DomainException.NotFound(
                "legacy_storage_reference",
                "Legacy storage references must be migrated to Azurite by an administrator");
        }

        var bytes = await storage.ReadAsync(storageReference!, cancellationToken);
        if (bytes is null)
        {
            return null;
        }

        var fileName = SanitizeFileName(originalName ?? "attachment");
        return new FileDownloadResult(bytes, mimeType ?? "application/octet-stream", fileName);
    }

    public sealed record FileDownloadResult(byte[] Content, string ContentType, string FileName);

    private static string SanitizeFileName(string name)
    {
        var sanitized = name.Replace("\r", "", StringComparison.Ordinal)
            .Replace("\n", "", StringComparison.Ordinal)
            .Replace("\"", "", StringComparison.Ordinal);
        return sanitized.Length == 0 ? "attachment" : sanitized;
    }

    // ---------- DELETE /api/files/:id ----------

    public async Task<MessageResponse> DeleteAsync(
        CurrentUser caller, long fileId, CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;

        long? declarationPk = null;
        string? storageReference = null;
        await using (var load = new NpgsqlCommand(
            """
            SELECT l."declarationPk", f."storageReference"
            FROM "UploadedFile" f
            INNER JOIN "DeclarationFile" l ON l."fileId" = f.id
            WHERE f.id = $1
            """, connection))
        {
            load.Parameters.AddWithValue(fileId);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                declarationPk = Db.GetNullableInt64(reader, 0);
                storageReference = Db.GetNullableString(reader, 1);
            }
        }

        if (declarationPk is null)
        {
            throw DomainException.NotFound("file_not_found", "File not found");
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await using (var lockRow = new NpgsqlCommand(
                "SELECT status FROM \"Declaration\" WHERE \"declarationPk\" = $1 FOR UPDATE", connection, transaction))
            {
                lockRow.Parameters.AddWithValue(declarationPk.Value);
                var status = await lockRow.ExecuteScalarAsync(cancellationToken) as string;
                if (status is null)
                {
                    throw DomainException.NotFound("declaration_not_found", "Declaration not found");
                }

                if (status is not ("Draft" or "Returned"))
                {
                    throw DomainException.BadRequest(
                        "locked_declaration",
                        "Evidence is locked during review; files can be deleted only while a declaration is draft or returned");
                }
            }

            string? organizationId = null;
            long? declarerUserId = null;
            string? snapshotDepartment = null;
            await using (var loadDecl = new NpgsqlCommand(
                """
                SELECT d."organizationId", d."declarerUserId", s."department"
                FROM "Declaration" d
                LEFT JOIN "DeclarationSnapshot" s ON s."declarationPk" = d."declarationPk"
                WHERE d."declarationPk" = $1
                """, connection, transaction))
            {
                loadDecl.Parameters.AddWithValue(declarationPk.Value);
                await using var reader = await loadDecl.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    organizationId = Db.GetNullableInt64(reader, 0)?.ToString(CultureInfo.InvariantCulture);
                    declarerUserId = Db.GetNullableInt64(reader, 1);
                    snapshotDepartment = Db.GetNullableString(reader, 2);
                }
            }

            // Only the owner or an admin may delete evidence; reviewers cannot.
            if (declarerUserId is null || declarerUserId != caller.Id)
            {
                if (!UserAccessPolicy.IsAdmin(caller))
                {
                    throw DomainException.Forbidden("not_owner", "Only the declaration owner can delete evidence");
                }
            }

            if (DeclarationAccessPolicy.IsOutsideOrganizationScope(
                    caller, long.TryParse(organizationId, NumberStyles.None, CultureInfo.InvariantCulture, out var orgPk) ? orgPk : null))
            {
                throw DomainException.Forbidden("cannot_delete_other_organization", "Cannot delete evidence from another organization");
            }

            if (DeclarationAccessPolicy.IsCrossDepartmentLineManager(caller, snapshotDepartment))
            {
                throw DomainException.Forbidden("outside_department", "Access denied: declaration is outside your department");
            }

            if (storageReference is not null && !AttachmentCleanupQueue.IsAzuriteReference(storageReference))
            {
                throw DomainException.Unavailable(
                    "legacy_attachment_reference",
                    "Attachment storage migration required; ask an administrator to migrate existing uploads to Azurite");
            }

            // Transactional: cleanup enqueue, audit, join deletion, metadata
            // deletion. Actual blob removal is asynchronous/retryable.
            if (storageReference is not null)
            {
                await AttachmentCleanupQueue.EnqueueAsync(connection, transaction, storageReference, cancellationToken);
            }

            await using (var audit = new NpgsqlCommand(
                """
                INSERT INTO "DeclarationAuditEvent"
                    ("declarationPk", "declarationId", "organizationId", "actorUserId", "actorName",
                     action, "changedFields", "oldValues")
                SELECT d."declarationPk", d.id, d."organizationId", $2, $3,
                       'evidence_removed', ARRAY['files']::text[], CAST($4 AS jsonb)
                FROM "Declaration" d WHERE d."declarationPk" = $1
                """, connection, transaction))
            {
                audit.Parameters.AddWithValue(declarationPk.Value);
                audit.Parameters.AddWithValue(caller.Id);
                audit.Parameters.AddWithValue(Db.Text(caller.Name));
                audit.Parameters.AddWithValue(System.Text.Json.JsonSerializer.Serialize(new
                {
                    files = new[] { new { fileId } },
                }));
                await audit.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var deleteLink = new NpgsqlCommand(
                "DELETE FROM \"DeclarationFile\" WHERE \"fileId\" = $1", connection, transaction))
            {
                deleteLink.Parameters.AddWithValue(fileId);
                await deleteLink.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var deleteFile = new NpgsqlCommand(
                "DELETE FROM \"UploadedFile\" WHERE id = $1", connection, transaction))
            {
                deleteFile.Parameters.AddWithValue(fileId);
                await deleteFile.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }

        return new MessageResponse("File deleted");
    }

    private static void RequireFileScope(
        CurrentUser caller, long? organizationId, string? snapshotDepartment,
        long? declarerUserId, bool requireOwnerOrAssignee = false, long? declarationPk = null,
        bool isAssignedApprover = false, bool allowCrossOrgHr = false)
    {
        if (UserAccessPolicy.IsAdmin(caller))
        {
            return;
        }

        if (DeclarationAccessPolicy.IsOutsideOrganizationScope(caller, organizationId) && !allowCrossOrgHr)
        {
            throw DomainException.Forbidden("cannot_access_other_organization", "Access denied: declaration is outside your organization");
        }

        if (DeclarationAccessPolicy.IsCrossDepartmentLineManager(caller, snapshotDepartment))
        {
            throw DomainException.Forbidden("outside_department", "Access denied: declaration is outside your department");
        }

        if (requireOwnerOrAssignee)
        {
            var isOwner = declarerUserId is not null && declarerUserId == caller.Id;
            if (!isOwner && declarationPk is not null && !isAssignedApprover)
            {
                throw DomainException.Forbidden("not_owner_or_assignee", "Access denied");
            }
        }
    }

    private static async Task<bool> IsAssignedToWorkflowStepAsync(
        NpgsqlConnection connection, long declarationPk, long userId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM \"WorkflowInstanceStep\" WHERE \"declarationPk\" = $1 AND \"assigneeId\" = $2)",
            connection);
        command.Parameters.AddWithValue(declarationPk);
        command.Parameters.AddWithValue(userId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}

/// <summary>Content-signature checks for the upload allow-list.</summary>
public static class FileSignatureValidator
{
    public static bool Matches(string extension, byte[] content)
    {
        var normalized = extension.ToLowerInvariant();
        return normalized switch
        {
            ".pdf" => content.Length >= 5 &&
                content[0] == 0x25 && content[1] == 0x50 && content[2] == 0x44 && content[3] == 0x46 && content[4] == 0x2D,
            ".png" => content.Length >= 8 &&
                content[0] == 0x89 && content[1] == 0x50 && content[2] == 0x4E && content[3] == 0x47 &&
                content[4] == 0x0D && content[5] == 0x0A && content[6] == 0x1A && content[7] == 0x0A,
            ".jpg" or ".jpeg" => content.Length >= 3 &&
                content[0] == 0xFF && content[1] == 0xD8 && content[2] == 0xFF,
            ".webp" => content.Length >= 12 &&
                content[0] == 0x52 && content[1] == 0x49 && content[2] == 0x46 && content[3] == 0x46 &&
                content[8] == 0x57 && content[9] == 0x45 && content[10] == 0x42 && content[11] == 0x50,
            ".xlsx" or ".docx" => content.Length >= 4 &&
                content[0] == 0x50 && content[1] == 0x4B && content[2] == 0x03 && content[3] == 0x04,
            ".gif" => content.Length >= 6 &&
                content[0] == 0x47 && content[1] == 0x49 && content[2] == 0x46 && content[3] == 0x38 &&
                (content[4] == 0x37 || content[4] == 0x39) && content[5] == 0x61,
            // Text has no magic-byte signature — any byte content is valid.
            ".txt" => true,
            _ => false,
        };
    }
}
