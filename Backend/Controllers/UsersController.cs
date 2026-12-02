using Backend.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Backend.Controllers;

[ApiController]
[Route("api/users")]
public class UsersController : ControllerBase
{
    [HttpGet("{id:long}")]
    [Authorize(Policy = AuthorizationPolicies.Declaration.AdminOrOwner)]
    public async Task<ActionResult<UserDto>> GetById(long id, [FromServices] IUserService userService, CancellationToken ct)
    {
        var user = await userService.GetByIdAsync(id, ct);
        if (user == null)
            return NotFound(new { error = "User not found" });
        return Ok(user);
    }

    [HttpGet("managers")]
    [Authorize(Policy = AuthorizationPolicies.Declaration.AdminOrApprover)]
    public async Task<ActionResult<IReadOnlyList<ManagerDto>>> GetManagers(
        [FromQuery] long? organizationId,
        [FromServices] IUserService userService,
        CancellationToken ct)
    {
        var managers = await userService.GetManagersAsync(organizationId, ct);
        return Ok(managers);
    }

    [HttpGet("departments")]
    [Authorize(Policy = AuthorizationPolicies.Declaration.AdminOrApprover)]
    public async Task<ActionResult<IReadOnlyList<string>>> GetDepartments(
        [FromQuery] long? organizationId,
        [FromServices] IUserService userService,
        CancellationToken ct)
    {
        var departments = await userService.GetDepartmentsAsync(organizationId, ct);
        return Ok(departments);
    }

    [HttpGet("organizations")]
    [Authorize(Policy = AuthorizationPolicies.Declaration.AdminOrApprover)]
    public async Task<ActionResult<IReadOnlyList<OrganizationDto>>> GetOrganizations(
        [FromServices] IUserService userService,
        CancellationToken ct)
    {
        var orgs = await userService.GetOrganizationsAsync(ct);
        return Ok(orgs);
    }
}