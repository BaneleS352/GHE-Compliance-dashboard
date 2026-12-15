using Backend.Contracts;
using Backend.Database;
using Backend.Security;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Backend.Controllers;

/// <summary>Port of <c>routes/auth.ts</c> /me plus the scoped user lookups
/// from <c>routes/users.ts</c>. The `/me` route syncs staff profiles using the
/// delegated Graph token header only for that flow.</summary>
[ApiController]
[Route("api/auth")]
public sealed class AuthController(
    ICurrentUserContext currentUser,
    Services.StaffProfileSyncService staffSync,
    NpgsqlDataSource dataSource) : ControllerBase
{
    [HttpGet("me")]
    public async Task<ActionResult<AuthMeResponse>> Me(CancellationToken cancellationToken)
    {
        var graphToken = Request.Headers["X-Microsoft-Graph-Token"].FirstOrDefault();
        var objectId = User.FindFirst("oid")?.Value ?? "";

        CurrentUser user;
        var provisionedNow = false;
        try
        {
            user = await currentUser.RequireUserAsync(cancellationToken);
        }
        catch (DomainException exception) when (exception.ErrorCode == "identity_not_provisioned")
        {
            // First-login onboarding is scoped to /api/auth/me only: the
            // validated Entra subject may establish a local link through the
            // verified Graph/HIS identity chain. Every other route keeps the
            // default deny.
            var provisionedId = string.IsNullOrWhiteSpace(objectId)
                ? null
                : await staffSync.ProvisionAsync(objectId, graphToken, cancellationToken);
            if (provisionedId is null)
            {
                throw;
            }

            user = await currentUser.RequireUserAsync(cancellationToken);
            provisionedNow = true;
        }

        if (!provisionedNow)
        {
            await staffSync.SyncAsync(user.Id, objectId, graphToken, cancellationToken);
        }

        // Staff sync can update the HIS employee code that grants configured
        // admin capability. Re-resolve the local account after sync so a
        // grant or removal takes effect on this sign-in.
        user = await currentUser.RequireUserAsync(cancellationToken);

        var profile = await LoadProfileAsync(user, cancellationToken);
        if (profile is null)
        {
            throw DomainException.NotFound("user_not_found");
        }

        return Ok(profile);
    }

    private async Task<AuthMeResponse?> LoadProfileAsync(CurrentUser user, CancellationToken cancellationToken)
    {
        // Field names follow the Node /me contract: the frontend User type
        // reads managerId, employmentStatus, and employmentType.
        const string sql = """
            SELECT u.id, u.name, u.email, u.role, u."isActive", u."teamMemberNumber",
                   d.name AS department, u.position, m.name AS lineManager,
                   u."managerId", u."organizationId", u."staffBranchCode",
                   u."staffEmploymentStatus" AS employmentStatus,
                   u."staffEmploymentType" AS employmentType,
                   u."staffProfileSyncedAt", u."staffTerminationDate",
                   u."localAuthEnabled", u."passwordEnrollmentRequired"
            FROM "User" u
            LEFT JOIN "Department" d ON d.id = u."departmentId"
            LEFT JOIN "User" m ON m.id = u."managerId"
            WHERE u.id = $1
            """;
        await using var command = new NpgsqlCommand(sql, await dataSource.OpenConnectionAsync(cancellationToken));
        command.Parameters.AddWithValue(user.Id);
        await using var _conn = command.Connection;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new AuthMeResponse(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetBoolean(4),
            Db.GetNullableString(reader, 5),
            Db.GetNullableString(reader, 6),
            Db.GetNullableString(reader, 7),
            Db.GetNullableString(reader, 8),
            Db.GetNullableInt64(reader, 9),
            Db.GetNullableInt64(reader, 10),
            Db.GetNullableString(reader, 11),
            Db.GetNullableString(reader, 12),
            Db.GetNullableString(reader, 13),
            Db.GetNullableDateTime(reader, 14),
            Db.GetNullableDateTime(reader, 15),
            reader.GetBoolean(16),
            reader.GetBoolean(17),
            user.IsAdmin || UserAccessPolicy.IsAdmin(user),
            UserAccessPolicy.IsApprover(user));
    }
}

/// <summary>Port of <c>routes/users.ts</c>: scoped managers, departments,
/// organizations, and user detail (PII-scope rules preserved).</summary>
[ApiController]
[Route("api/users")]
public sealed class UsersController(
    NpgsqlDataSource dataSource,
    ICurrentUserContext currentUser) : ControllerBase
{
    [HttpGet("managers")]
    public async Task<ActionResult<IReadOnlyList<ManagerDto>>> Managers(
        [FromQuery] string? organizationId, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        long? orgPk = null;
        if (!string.IsNullOrWhiteSpace(organizationId))
        {
            if (!long.TryParse(organizationId, out var parsed) || parsed <= 0)
            {
                throw DomainException.BadRequest("invalid_organization", "Invalid organizationId");
            }

            orgPk = parsed;
            if (orgPk?.ToString(System.Globalization.CultureInfo.InvariantCulture) != user.OrganizationId &&
                !UserAccessPolicy.IsAdmin(user))
            {
                throw DomainException.Forbidden("cross_organization", "Access denied");
            }
        }

        const string sql = """
            SELECT u.id, u.name, u.email, u.position, d.name, u."organizationId"
            FROM "User" u
            LEFT JOIN "Department" d ON d.id = u."departmentId"
            WHERE (u.role IN ('admin', 'approver') OR EXISTS (
                    SELECT 1 FROM "User" reports
                    WHERE reports."managerId" = u.id AND reports."isActive" = true))
              AND ($1::bigint IS NULL OR u."organizationId" = $1 OR u."organizationId" IS NULL)
            ORDER BY u.name ASC
            """;
        var managers = new List<ManagerDto>();
        await using var command = new NpgsqlCommand(sql, await dataSource.OpenConnectionAsync(cancellationToken));
        command.Parameters.AddWithValue(Db.BigInt(orgPk));
        await using var _conn = command.Connection;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            managers.Add(new ManagerDto(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                Db.GetNullableString(reader, 3),
                Db.GetNullableString(reader, 4),
                Db.GetNullableInt64(reader, 5)));
        }

        return Ok(managers);
    }

    [HttpGet("departments")]
    public async Task<ActionResult<IReadOnlyList<string>>> Departments(
        [FromQuery] string? organizationId, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        long? orgPk = null;
        if (!string.IsNullOrWhiteSpace(organizationId))
        {
            if (!long.TryParse(organizationId, out var parsed) || parsed <= 0)
            {
                throw DomainException.BadRequest("invalid_organization", "Invalid organizationId");
            }

            orgPk = parsed;
            if (orgPk?.ToString(System.Globalization.CultureInfo.InvariantCulture) != user.OrganizationId &&
                !UserAccessPolicy.IsAdmin(user))
            {
                throw DomainException.Forbidden("cross_organization", "Access denied");
            }
        }

        const string sql = """
            SELECT name FROM "Department"
            WHERE ($1::bigint IS NULL AND $2::boolean = false AND "organizationId" = $3)
               OR ($1::bigint IS NOT NULL AND "organizationId" = $1)
               OR ($2::boolean = true)
            ORDER BY name ASC
            """;
        var callerOrg = user.OrganizationId is { Length: > 0 } orgText && long.TryParse(orgText, out var callerOrgPk)
            ? callerOrgPk
            : (long?)null;
        var departments = new List<string>();
        await using var command = new NpgsqlCommand(sql, await dataSource.OpenConnectionAsync(cancellationToken));
        command.Parameters.AddWithValue(Db.BigInt(orgPk));
        command.Parameters.AddWithValue(UserAccessPolicy.IsAdmin(user));
        command.Parameters.AddWithValue(Db.BigInt(callerOrg));
        await using var _conn = command.Connection;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            departments.Add(reader.GetString(0));
        }

        return Ok(departments);
    }

    [HttpGet("organizations")]
    public async Task<ActionResult<IReadOnlyList<OrganizationDto>>> Organizations(
        CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        var organizations = new List<OrganizationDto>();
        const string sql = "SELECT id, name, \"shortCode\" FROM \"Organization\" ORDER BY name ASC";
        await using (var command = new NpgsqlCommand(sql, await dataSource.OpenConnectionAsync(cancellationToken)))
        {
            await using var _conn = command.Connection;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                organizations.Add(new OrganizationDto(reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
            }
        }

        if (UserAccessPolicy.IsAdmin(user))
        {
            return Ok(organizations);
        }

        if (user.OrganizationId is not { Length: > 0 })
        {
            return Ok(Array.Empty<OrganizationDto>());
        }

        return Ok(organizations
            .Where(organization => organization.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) == user.OrganizationId)
            .ToList());
    }

    [HttpGet("{id:long}")]
    public async Task<ActionResult<AdminUserDto>> Detail(
        long id, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        const string sql = """
            SELECT u.id, u.name, u.email, u.role, u."isActive", u."teamMemberNumber",
                   COALESCE(d.name, ''), u.position, COALESCE(m.name, ''), u."organizationId",
                   u."organizationId", org.name
            FROM "User" u
            LEFT JOIN "Department" d ON d.id = u."departmentId"
            LEFT JOIN "User" m ON m.id = u."managerId"
            LEFT JOIN "Organization" org ON org.id = u."organizationId"
            WHERE u.id = $1
            """;
        await using var command = new NpgsqlCommand(sql, await dataSource.OpenConnectionAsync(cancellationToken));
        command.Parameters.AddWithValue(id);
        await using var _conn = command.Connection;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw DomainException.NotFound("user_not_found");
        }

        var targetOrg = Db.GetNullableInt64(reader, 9);
        if (!UserAccessPolicy.IsAdmin(user) && targetOrg is not null &&
            targetOrg.ToString() != user.OrganizationId)
        {
            throw DomainException.Forbidden("out_of_scope", "Access denied");
        }

        return Ok(new AdminUserDto(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetBoolean(4),
            Db.GetNullableString(reader, 5) ?? "",
            reader.GetString(6),
            Db.GetNullableString(reader, 7) ?? "",
            reader.GetString(8),
            Db.GetNullableInt64(reader, 10)));
    }
}
