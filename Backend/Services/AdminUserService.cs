using System.Text.Json;
using Backend.Configuration;
using Backend.Contracts;
using Backend.Database;
using Backend.Security;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// Admin user management. Port of <c>routes/admin/users.ts</c>: role/status
/// last-admin serialization, pending-approval delete guard, identity-link
/// audit transaction, and org-consistent department/manager resolution.
/// </summary>
public sealed class AdminUserService(NpgsqlDataSource dataSource, IConfiguration configuration)
{
    private string OidcIssuer
    {
        get
        {
            // Empty-string env values must fall back like unset ones (Node
            // process.env || semantics).
            var issuer = configuration[AppSettings.OidcIssuer];
            if (string.IsNullOrWhiteSpace(issuer)) issuer = configuration[AppSettings.OidcAuthority];
            if (string.IsNullOrWhiteSpace(issuer))
            {
                throw new InvalidOperationException("OIDC issuer configuration is required.");
            }

            return issuer;
        }
    }

    private const string UserResponseSql = """
        SELECT u.id, u.name, u.email, u.role, u."isActive",
               u."teamMemberNumber", COALESCE(d.name, '') AS department,
               u.position, COALESCE(m.name, '') AS "lineManager", u."organizationId"
        FROM "User" u
        LEFT JOIN "Department" d ON d.id = u."departmentId"
        LEFT JOIN "User" m ON m.id = u."managerId"
        WHERE u.id = $1
        """;

    // ---------- List / detail ----------

    public async Task<IReadOnlyList<AdminUserDto>> ListUsersAsync(
        string? search, string? role, int limit, int offset, CancellationToken cancellationToken)
    {
        var take = Math.Clamp(limit == 0 ? 100 : limit, 1, 500);
        var skip = Math.Max(offset, 0);
        var trimmedSearch = search?.Trim();
        if (trimmedSearch is { Length: > 100 })
        {
            trimmedSearch = trimmedSearch[..100];
        }

        // UI labels map to stored role values; unknown strings filter literally.
        var storedRole = role is { Length: > 0 } && role != "All Roles"
            ? UserAccessPolicy.RoleLabelMap.TryGetValue(role, out var mapped) ? mapped : role
            : null;

        var sql = """
            SELECT u.id, u.name, u.email, u.role, u."isActive",
                   u."teamMemberNumber", COALESCE(d.name, '') AS department,
                   u.position, COALESCE(m.name, '') AS "lineManager", u."organizationId"
            FROM "User" u
            LEFT JOIN "Department" d ON d.id = u."departmentId"
            LEFT JOIN "User" m ON m.id = u."managerId"
            WHERE ($1::text IS NULL OR u."name" ILIKE $1 OR u."email" ILIKE $1
                   OR ($2::bigint IS NOT NULL AND u.id = $2))
              AND ($3::text IS NULL OR u."role" = $3)
            ORDER BY u."name" ASC
            LIMIT $4 OFFSET $5
            """;

        long? numericSearch = null;
        var likePattern = (string?)null;
        if (trimmedSearch is { Length: > 0 })
        {
            likePattern = $"%{trimmedSearch}%";
            if (long.TryParse(trimmedSearch, out var numeric))
            {
                numericSearch = numeric;
            }
        }

        var users = new List<AdminUserDto>();
        await using var command = new NpgsqlCommand(sql, await dataSource.OpenConnectionAsync(cancellationToken));
        await using var _conn = command.Connection;
        command.Parameters.AddWithValue(Db.Text(likePattern));
        command.Parameters.AddWithValue(Db.BigInt(numericSearch));
        command.Parameters.AddWithValue(Db.Text(storedRole));
        command.Parameters.AddWithValue(take);
        command.Parameters.AddWithValue(skip);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            users.Add(ReadUserDto(reader));
        }

        return users;
    }

    public async Task<AdminUserDto?> GetUserAsync(long id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(UserResponseSql, await dataSource.OpenConnectionAsync(cancellationToken));
        await using var _conn = command.Connection;
        command.Parameters.AddWithValue(id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadUserDto(reader) : null;
    }

    private static AdminUserDto ReadUserDto(NpgsqlDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetBoolean(4),
        Db.GetNullableString(reader, 5) ?? "",
        reader.GetString(6),
        Db.GetNullableString(reader, 7) ?? "",
        reader.GetString(8),
        Db.GetNullableInt64(reader, 9));

    // ---------- Create ----------

    public async Task<AdminUserDto> CreateUserAsync(
        CreateUserRequest request, long actorId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Name) ||
            string.IsNullOrWhiteSpace(request.Email) || !IsValidEmail(request.Email) ||
            !IsValidRole(request.Role))
        {
            throw DomainException.BadRequest("invalid_request");
        }

        var email = request.Email.ToLowerInvariant();
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var duplicate = new NpgsqlCommand(
            "SELECT 1 FROM \"User\" WHERE \"email\" = $1", connection, transaction))
        {
            duplicate.Parameters.AddWithValue(email);
            if (await duplicate.ExecuteScalarAsync(cancellationToken) is not null)
            {
                throw DomainException.Conflict("duplicate_email", "A user with this email already exists");
            }
        }

        if (request.OrganizationId.HasValue)
        {
            await using var orgCheck = new NpgsqlCommand(
                "SELECT 1 FROM \"Organization\" WHERE id = $1", connection, transaction);
            orgCheck.Parameters.AddWithValue(request.OrganizationId.Value);
            if (await orgCheck.ExecuteScalarAsync(cancellationToken) is null)
            {
                throw DomainException.BadRequest("invalid_organization", "Invalid organizationId");
            }
        }

        var managerId = await ResolveManagerIdAsync(request.LineManager, connection, transaction, cancellationToken);
        await EnsureManagerOrgConsistencyAsync(managerId, request.OrganizationId, connection, transaction, cancellationToken);
        var departmentId = await ResolveDepartmentIdAsync(
            request.Department, request.OrganizationId, connection, transaction, cancellationToken);

        const string insertSql = """
            INSERT INTO "User" (name, email, role, "isActive", "teamMemberNumber", position, "managerId", "organizationId", "departmentId", "updatedAt")
            VALUES ($1, $2, $3, true, $4, $5, $6, $7, $8, now())
            RETURNING id
            """;
        long newId;
        await using (var insert = new NpgsqlCommand(insertSql, connection, transaction))
        {
            insert.Parameters.AddWithValue(request.Name);
            insert.Parameters.AddWithValue(email);
            insert.Parameters.AddWithValue(request.Role);
            insert.Parameters.AddWithValue(Db.Text(request.TeamMemberNumber));
            insert.Parameters.AddWithValue(Db.Text(request.Position));
            insert.Parameters.AddWithValue(Db.BigInt(managerId));
            insert.Parameters.AddWithValue(Db.BigInt(request.OrganizationId));
            insert.Parameters.AddWithValue(Db.BigInt(departmentId));
            newId = (long)(await insert.ExecuteScalarAsync(cancellationToken))!;
        }

        await transaction.CommitAsync(cancellationToken);
        return (await GetUserAsync(newId, cancellationToken))!;
    }

    // ---------- Update ----------

    public async Task<AdminUserDto> UpdateUserAsync(
        long id, UpdateUserRequest request, CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        long? existingOrganizationId;
        string? existingRole;
        bool existingIsActive;
        long? existingManagerId;
        await using (var existing = new NpgsqlCommand(
            "SELECT \"organizationId\", role, \"isActive\", \"managerId\" FROM \"User\" WHERE id = $1",
            connection, transaction))
        {
            existing.Parameters.AddWithValue(id);
            await using var reader = await existing.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw DomainException.NotFound("user_not_found", "User not found");
            }

            existingOrganizationId = Db.GetNullableInt64(reader, 0);
            existingRole = reader.GetString(1);
            existingIsActive = reader.GetBoolean(2);
            existingManagerId = Db.GetNullableInt64(reader, 3);
        }

        if (request.Email is not null)
        {
            if (!IsValidEmail(request.Email))
            {
                throw DomainException.BadRequest("invalid_request");
            }

            await using var duplicate = new NpgsqlCommand(
                "SELECT id FROM \"User\" WHERE \"email\" = $1", connection, transaction);
            duplicate.Parameters.AddWithValue(request.Email.ToLowerInvariant());
            await using var reader = await duplicate.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken) && reader.GetInt64(0) != id)
            {
                throw DomainException.Conflict("duplicate_email", "A user with this email already exists");
            }
        }

        if (request.Role is not null && !IsValidRole(request.Role))
        {
            throw DomainException.BadRequest("invalid_request");
        }

        var nextOrganizationId = existingOrganizationId;
        var hasOrganization = request.OrganizationId.HasValue;
        if (hasOrganization)
        {
            nextOrganizationId = ParseOrganizationElement(request.OrganizationId!.Value);
        }

        if (nextOrganizationId.HasValue)
        {
            await using var orgCheck = new NpgsqlCommand(
                "SELECT 1 FROM \"Organization\" WHERE id = $1", connection, transaction);
            orgCheck.Parameters.AddWithValue(nextOrganizationId.Value);
            if (await orgCheck.ExecuteScalarAsync(cancellationToken) is null)
            {
                throw DomainException.BadRequest("invalid_organization", "Invalid organizationId");
            }
        }

        long? managerId;
        if (request.LineManager.HasValue)
        {
            managerId = await ResolveManagerIdAsync(request.LineManager, connection, transaction, cancellationToken);
        }
        else
        {
            managerId = existingManagerId;
        }

        await EnsureManagerOrgConsistencyAsync(managerId, nextOrganizationId, connection, transaction, cancellationToken);

        long? departmentId = null;
        if (request.Department is not null)
        {
            departmentId = await ResolveDepartmentIdAsync(
                request.Department, nextOrganizationId, connection, transaction, cancellationToken);
        }

        // Serialize role/enablement changes with the admin set in stable order.
        var updates = new List<(string Column, object Value)>();
        if (request.Name is not null) updates.Add(("name", request.Name));
        if (request.Email is not null) updates.Add(("email", request.Email.ToLowerInvariant()));
        if (request.Role is not null) updates.Add(("role", request.Role));
        if (request.IsActive.HasValue) updates.Add(("\"isActive\"", request.IsActive.Value));
        if (request.Department is not null) updates.Add(("\"departmentId\"", Db.BigInt(departmentId)));
        if (request.TeamMemberNumber is not null) updates.Add(("\"teamMemberNumber\"", request.TeamMemberNumber));
        if (request.Position is not null) updates.Add(("position", request.Position));
        if (request.LineManager.HasValue) updates.Add(("\"managerId\"", Db.BigInt(managerId)));
        if (hasOrganization) updates.Add(("\"organizationId\"", Db.BigInt(nextOrganizationId)));

        if (request.Role is not null || request.IsActive.HasValue)
        {
            await using (var lockAdmins = new NpgsqlCommand(
                "SELECT id FROM \"User\" WHERE role = 'admin' ORDER BY id FOR UPDATE", connection, transaction))
            {
                await lockAdmins.ExecuteNonQueryAsync(cancellationToken);
            }

            var removesActiveAdmin = existingRole == UserAccessPolicy.AdminRole && existingIsActive &&
                ((request.Role is not null && request.Role != UserAccessPolicy.AdminRole) ||
                 request.IsActive == false);
            if (removesActiveAdmin)
            {
                await using var count = new NpgsqlCommand(
                    "SELECT COUNT(*) FROM \"User\" WHERE role = 'admin' AND \"isActive\" = true",
                    connection, transaction);
                var activeAdmins = (long)(await count.ExecuteScalarAsync(cancellationToken))!;
                if (activeAdmins <= 1)
                {
                    throw DomainException.BadRequest(
                        "last_admin", "Cannot disable or demote the last active admin user");
                }
            }
        }

        var setClause = string.Join(", ", updates.Select((update, index) => $"{update.Column} = ${index + 1}"));
        // Prisma @updatedAt parity: every user update refreshes the timestamp.
        setClause += $", \"updatedAt\" = now()";
        await using var updateCommand = new NpgsqlCommand(
            $"UPDATE \"User\" SET {setClause} WHERE id = ${updates.Count + 1}", connection, transaction);
        foreach (var update in updates)
        {
            updateCommand.Parameters.AddWithValue(update.Value);
        }

        updateCommand.Parameters.AddWithValue(id);
        var affected = await updateCommand.ExecuteNonQueryAsync(cancellationToken);
        if (affected == 0)
        {
            throw DomainException.NotFound("user_not_found", "User not found");
        }

        await transaction.CommitAsync(cancellationToken);
        return (await GetUserAsync(id, cancellationToken))!;
    }

    // ---------- Delete ----------

    public async Task<MessageResponse> DeleteUserAsync(long id, CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var lockAdmins = new NpgsqlCommand(
            "SELECT id FROM \"User\" WHERE role = 'admin' ORDER BY id FOR UPDATE", connection, transaction))
        {
            await lockAdmins.ExecuteNonQueryAsync(cancellationToken);
        }

        string? role;
        bool isActive;
        await using (var target = new NpgsqlCommand(
            "SELECT role, \"isActive\" FROM \"User\" WHERE id = $1 FOR UPDATE", connection, transaction))
        {
            target.Parameters.AddWithValue(id);
            await using var reader = await target.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw DomainException.NotFound("user_not_found", "User not found");
            }

            role = reader.GetString(0);
            isActive = reader.GetBoolean(1);
        }

        await using (var identityAudit = new NpgsqlCommand(
            """
            SELECT 1 FROM "IdentityLinkAudit"
            WHERE "targetUserId" = $1 OR "actorUserId" = $1
            LIMIT 1
            """, connection, transaction))
        {
            identityAudit.Parameters.AddWithValue(id);
            if (await identityAudit.ExecuteScalarAsync(cancellationToken) is not null)
            {
                throw DomainException.BadRequest(
                    "identity_audit_history",
                    "Cannot delete a user with identity-link audit history; disable the account instead");
            }
        }

        if (role == UserAccessPolicy.AdminRole)
        {
            await using var counts = new NpgsqlCommand(
                """
                SELECT COUNT(*), COUNT(*) FILTER (WHERE "isActive" = true)
                FROM "User" WHERE role = 'admin'
                """, connection, transaction);
            await using var reader = await counts.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            var adminCount = reader.GetInt64(0);
            var activeAdminCount = reader.GetInt64(1);
            var effectiveActiveAdmins = isActive ? activeAdminCount : adminCount;
            if (adminCount <= 1 || (isActive && effectiveActiveAdmins <= 1))
            {
                throw DomainException.BadRequest("last_admin", "Cannot delete the last admin user");
            }
        }

        await using (var pending = new NpgsqlCommand(
            """
            SELECT 1 FROM "WorkflowInstanceStep"
            WHERE "assigneeId" = $1 AND status = 'pending'
            LIMIT 1
            """, connection, transaction))
        {
            pending.Parameters.AddWithValue(id);
            if (await pending.ExecuteScalarAsync(cancellationToken) is not null)
            {
                throw DomainException.BadRequest(
                    "pending_approval", "Cannot delete user with active pending approvals");
            }
        }

        await using var delete = new NpgsqlCommand("DELETE FROM \"User\" WHERE id = $1", connection, transaction);
        delete.Parameters.AddWithValue(id);
        await delete.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new MessageResponse("User deleted");
    }

    // ---------- Identity link ----------

    public async Task LinkIdentityAsync(
        long id, IdentityLinkRequest request, long actorId, CancellationToken cancellationToken)
    {
        var providerSubject = request.ProviderSubject;
        var subjectIsUuid = Guid.TryParse(providerSubject, out var subjectGuid);
        if (providerSubject.Length == 0 || !subjectIsUuid || subjectGuid == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.EvidenceReference) ||
            request.EvidenceReference.Trim().Length is < 8 or > 200)
        {
            throw DomainException.BadRequest("invalid_identity_link", "Invalid identity link request");
        }

        var subject = providerSubject.ToLowerInvariant();
        var issuer = OidcIssuer;
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        long updated;
        await using (var link = new NpgsqlCommand(
            """
            UPDATE "User"
            SET "providerSubject" = $1, "providerIssuer" = $2
            WHERE id = $3 AND "providerSubject" IS NULL
            """, connection, transaction))
        {
            link.Parameters.AddWithValue(subject);
            link.Parameters.AddWithValue(issuer);
            link.Parameters.AddWithValue(id);
            try
            {
                updated = await link.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                // The subject is already linked to another user: a stable
                // conflict, not a 500.
                throw DomainException.Conflict(
                    "subject_in_use", "Provider identity is already linked to another user");
            }
        }

        if (updated != 1)
        {
            throw DomainException.Conflict(
                "link_conflict", "User is missing or already has a provider identity link");
        }

        await using (var audit = new NpgsqlCommand(
            """
            INSERT INTO "IdentityLinkAudit"
                ("targetUserId", "actorUserId", "actorType", "providerIssuer", "providerSubject", "evidenceReference")
            VALUES ($1, $2, 'admin', $3, $4, $5)
            """, connection, transaction))
        {
            audit.Parameters.AddWithValue(id);
            audit.Parameters.AddWithValue(actorId);
            audit.Parameters.AddWithValue(issuer);
            audit.Parameters.AddWithValue(subject);
            audit.Parameters.AddWithValue(request.EvidenceReference.Trim());
            try
            {
                await audit.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                throw DomainException.Conflict(
                    "subject_in_use", "Provider identity is already linked to another user");
            }
        }

        await transaction.CommitAsync(cancellationToken);
    }

    // ---------- Shared resolvers ----------

    private static bool IsValidRole(string role) =>
        role is UserAccessPolicy.AdminRole or UserAccessPolicy.ApproverRole or UserAccessPolicy.TeamMemberRole;

    private static long? ParseOrganizationElement(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var numeric))
        {
            return numeric;
        }

        if (element.ValueKind == JsonValueKind.String &&
            long.TryParse(element.GetString(), out var parsed))
        {
            return parsed;
        }

        throw DomainException.BadRequest("invalid_request", "Expected a numeric identifier");
    }

    private static bool IsValidEmail(string email) =>
        !string.IsNullOrWhiteSpace(email) &&
        email.Contains('@', StringComparison.Ordinal) &&
        !email.Contains(' ', StringComparison.Ordinal) &&
        email.Length <= 254;

    /// <summary>
    /// Resolves the authoritative managerId FK from a lineManager DTO input
    /// (numeric id as number/numeric string, or display name). Node currently
    /// resolves an unresolvable non-empty reference to null (no link); the
    /// reject-with-400 hardening remains an open decision (plan §Phase 4).
    /// </summary>
    private static async Task<long?> ResolveManagerIdAsync(
        JsonElement? input, NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (!input.HasValue)
        {
            return null;
        }

        var element = input.Value;
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Number)
        {
            if (!element.TryGetInt64(out var numericId))
            {
                throw DomainException.BadRequest("invalid_manager", "Expected a user reference");
            }

            return await FindUserIdAsync(numericId.ToString(), connection, transaction, cancellationToken);
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw DomainException.BadRequest("invalid_manager", "Expected a user reference");
        }

        var trimmed = element.GetString()?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        if (long.TryParse(trimmed, out var parsedId))
        {
            var byId = await FindUserIdAsync(trimmed, connection, transaction, cancellationToken);
            if (byId.HasValue)
            {
                return byId;
            }
        }

        return await FindUserIdByNameAsync(trimmed, connection, transaction, cancellationToken);
    }

    private static async Task<long?> FindUserIdAsync(
        string id, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id FROM \"User\" WHERE id = $1", connection, transaction);
        command.Parameters.AddWithValue(long.Parse(id));
        return await command.ExecuteScalarAsync(cancellationToken) as long?;
    }

    private static async Task<long?> FindUserIdByNameAsync(
        string name, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id FROM \"User\" WHERE name = $1", connection, transaction);
        command.Parameters.AddWithValue(name);
        return await command.ExecuteScalarAsync(cancellationToken) as long?;
    }

    /// <summary>Organization-consistency invariant at the write boundary
    /// (port of <c>services/orgConsistency.ts</c>).</summary>
    private static async Task EnsureManagerOrgConsistencyAsync(
        long? managerId, long? organizationId, NpgsqlConnection connection,
        NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        if (managerId is null || organizationId is null)
        {
            return;
        }

        await using var command = new NpgsqlCommand(
            "SELECT \"organizationId\", name FROM \"User\" WHERE id = $1",
            connection, transaction);
        command.Parameters.AddWithValue(managerId.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return;
        }

        var managerOrg = Db.GetNullableInt64(reader, 0);
        var managerName = reader.GetString(1);
        if (managerOrg is not null && managerOrg != organizationId)
        {
            throw DomainException.BadRequest(
                "manager_cross_org", $"Manager \"{managerName}\" belongs to another organization");
        }
    }

    /// <summary>Resolves a department display name to the organization-scoped
    /// Department master row, creating it when missing (port of
    /// <c>services/normalization.ts resolveDepartmentId</c>).</summary>
    private static async Task<long?> ResolveDepartmentIdAsync(
        string? name, long? organizationId, NpgsqlConnection connection,
        NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        var clean = name?.Trim() ?? "";
        if (clean.Length == 0 || organizationId is null)
        {
            return null;
        }

        await using var existing = new NpgsqlCommand(
            "SELECT id FROM \"Department\" WHERE name = $1 AND \"organizationId\" = $2",
            connection, transaction);
        existing.Parameters.AddWithValue(clean);
        existing.Parameters.AddWithValue(organizationId.Value);
        if (await existing.ExecuteScalarAsync(cancellationToken) is long found)
        {
            return found;
        }

        await using var create = new NpgsqlCommand(
            """
            INSERT INTO "Department" (name, "organizationId", "updatedAt")
            VALUES ($1, $2, now())
            RETURNING id
            """, connection, transaction);
        create.Parameters.AddWithValue(clean);
        create.Parameters.AddWithValue(organizationId.Value);
        try
        {
            return (long)(await create.ExecuteScalarAsync(cancellationToken))!;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // Another request created the row first; re-read.
            await using var retry = new NpgsqlCommand(
                "SELECT id FROM \"Department\" WHERE name = $1 AND \"organizationId\" = $2",
                connection, transaction);
            retry.Parameters.AddWithValue(clean);
            retry.Parameters.AddWithValue(organizationId.Value);
            return await retry.ExecuteScalarAsync(cancellationToken) as long?;
        }
    }
}

/// <summary>Request-body extension used to distinguish absent from explicit
/// null JSON properties for partial updates.</summary>
internal static class JsonElementExtensions
{
    public static bool HasExplicitNull(this System.Text.Json.JsonElement? element, string property)
    {
        if (!element.HasValue)
        {
            return false;
        }

        return element.Value.ValueKind == JsonValueKind.Null;
    }
}
