using Backend.Contracts;
using Backend.Database;
using Backend.Security;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;

namespace Backend.Controllers;

/// <summary>Port of <c>routes/admin/dashboard.ts</c>: admin-only aggregate.</summary>
[ApiController]
[Route("api/admin/dashboard")]
public sealed class AdminDashboardController(
    AdminConfigService configService,
    ICurrentUserContext currentUser) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<AdminDashboardResponse>> GetDashboard(CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        return Ok(await configService.GetDashboardAsync(cancellationToken));
    }
}

/// <summary>Port of <c>routes/admin/config.ts</c> minus organizations.</summary>
[ApiController]
[Route("api/admin/config")]
public sealed class AdminConfigController(
    AdminConfigService configService,
    ICurrentUserContext currentUser) : ControllerBase
{
    [HttpGet("public")]
    public async Task<ActionResult<SystemConfigPublicDto>> GetPublic(CancellationToken cancellationToken)
    {
        _ = await currentUser.RequireUserAsync(cancellationToken);
        var config = await configService.GetPublicConfigAsync(cancellationToken);
        if (config is null)
        {
            throw DomainException.NotFound("config_not_found");
        }

        return Ok(config);
    }

    [HttpGet]
    public async Task<ActionResult<SystemConfigDto>> Get(CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        var config = await configService.GetFullConfigAsync(cancellationToken);
        if (config is null)
        {
            throw DomainException.NotFound("config_not_found");
        }

        return Ok(config);
    }

    [HttpPut]
    public async Task<ActionResult<SystemConfigDto>> Update(
        UpdateSystemConfigRequest request, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        return Ok(await configService.UpdateConfigAsync(request, cancellationToken));
    }

    [HttpGet("dropdowns")]
    public async Task<ActionResult<DropdownsDto>> GetDropdowns(
        [FromQuery] string? organizationId, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        long? orgPk = null;
        if (organizationId is { Length: > 0 })
        {
            if (!long.TryParse(organizationId, out var parsed) || parsed <= 0)
            {
                throw DomainException.BadRequest("invalid_organization", "Invalid organizationId");
            }

            orgPk = parsed;
        }

        return Ok(await configService.GetDropdownsAsync(orgPk, cancellationToken));
    }

    // Retired with the Dropdowns table; always 410 Gone (parity behavior).
    [HttpPut("dropdowns")]
    public IActionResult PutDropdowns() => new ObjectResult(new
    {
        error = "Dropdowns are now served from department master data and fixed domain lists and can no longer be edited via this endpoint",
    })
    {
        StatusCode = StatusCodes.Status410Gone,
    };

    [HttpGet("approval-options")]
    public async Task<ActionResult<IReadOnlyList<ApprovalOptionDto>>> GetApprovalOptions(CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        return Ok(await configService.GetApprovalOptionsAsync(cancellationToken));
    }

    [HttpPost("approval-options")]
    public async Task<ActionResult<ApprovalOptionDto>> CreateApprovalOption(
        ApprovalOptionUpsertRequest request, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        var created = await configService.CreateApprovalOptionAsync(request, cancellationToken);
        // Node returns only {value,label}; preserve the documented omission.
        return Created($"/api/admin/config/approval-options/{created.Id}",
            new { created.Value, created.Label });
    }

    [HttpPut("approval-options/{id}")]
    public async Task<ActionResult<ApprovalOptionDto>> UpdateApprovalOption(
        string id, ApprovalOptionUpdateRequest request, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        var updated = await configService.UpdateApprovalOptionAsync(id, request, cancellationToken);
        // Node returns only {value,label} (documented contract discrepancy).
        return Ok(new { updated.Value, updated.Label });
    }

    [HttpDelete("approval-options/{id}")]
    public async Task<ActionResult<MessageResponse>> DeleteApprovalOption(
        string id, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        return Ok(await configService.DeleteApprovalOptionAsync(id, cancellationToken));
    }

    [HttpGet("organizations")]
    public async Task<ActionResult<IReadOnlyList<OrganizationDto>>> GetOrganizations(CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        return Ok(await configService.GetOrganizationsAsync(cancellationToken));
    }

    [HttpPost("organizations")]
    public async Task<ActionResult<OrganizationDto>> CreateOrganization(
        OrganizationDto request, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        var created = await configService.CreateOrganizationAsync(request, cancellationToken);
        return Created($"/api/admin/config/organizations/{created.Id}", created);
    }

    [HttpGet("organizations/{id:long}")]
    public async Task<ActionResult<OrganizationDto>> GetOrganization(
        long id, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        var organizations = await configService.GetOrganizationsAsync(cancellationToken);
        var organization = organizations.FirstOrDefault(organization => organization.Id == id);
        if (organization is null)
        {
            throw DomainException.NotFound("organization_not_found");
        }

        return Ok(organization);
    }

    [HttpPut("organizations/{id:long}")]
    public async Task<ActionResult<OrganizationDto>> UpdateOrganization(
        long id, OrganizationDto request, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        return Ok(await configService.UpdateOrganizationAsync(id, request, cancellationToken));
    }

    [HttpDelete("organizations/{id:long}")]
    public async Task<ActionResult<MessageResponse>> DeleteOrganization(
        long id, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        return Ok(await configService.DeleteOrganizationAsync(id, cancellationToken));
    }
}

/// <summary>Port of <c>routes/admin/users.ts</c>.</summary>
[ApiController]
[Route("api/admin/users")]
public sealed class AdminUsersController(
    AdminUserService userService,
    ICurrentUserContext currentUser) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<AdminUserDto>>> List(
        [FromQuery] string? search,
        [FromQuery] string? role,
        [FromQuery] string? limit,
        [FromQuery] string? offset,
        CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        var parsedLimit = int.TryParse(limit, out var limitValue) ? limitValue : 100;
        var parsedOffset = int.TryParse(offset, out var offsetValue) ? offsetValue : 0;
        return Ok(await userService.ListUsersAsync(search, role, parsedLimit, parsedOffset, cancellationToken));
    }

    [HttpGet("{id:long}")]
    public async Task<ActionResult<AdminUserDto>> Get(long id, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        var target = await userService.GetUserAsync(id, cancellationToken);
        if (target is null)
        {
            throw DomainException.NotFound("user_not_found", "User not found");
        }

        return Ok(target);
    }

    [HttpPost]
    public async Task<ActionResult<AdminUserDto>> Create(
        CreateUserRequest request, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        var created = await userService.CreateUserAsync(request, user.Id, cancellationToken);
        return Created($"/api/admin/users/{created.Id}", created);
    }

    [HttpPut("{id:long}")]
    public async Task<ActionResult<AdminUserDto>> Update(
        long id, UpdateUserRequest request, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        return Ok(await userService.UpdateUserAsync(id, request, cancellationToken));
    }

    [HttpDelete("{id:long}")]
    public async Task<ActionResult<MessageResponse>> Delete(long id, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        return Ok(await userService.DeleteUserAsync(id, cancellationToken));
    }

    [HttpPost("{id:long}/identity-link")]
    public async Task<IActionResult> LinkIdentity(
        long id, IdentityLinkRequest request, CancellationToken cancellationToken)
    {
        var user = await currentUser.RequireUserAsync(cancellationToken);
        UserAccessPolicy.RequireAdmin(user);
        await userService.LinkIdentityAsync(id, request, user.Id, cancellationToken);
        return NoContent();
    }
}
