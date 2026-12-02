using Backend.Authentication;
using Microsoft.AspNetCore.Mvc;

namespace Backend.Controllers;

[ApiController]
[Route("api/auth")]
public class AuthController : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<AuthMeResponse>> GetMe()
    {
        var user = await CurrentUserResolver.ResolveAsync(
            new ClaimsPrincipal(new[] { { "oid", principal => "https://entra.example.com" } }),
            CancellationToken.None);
        return new AuthMeResponse(user.Id, user.Name, user.Email, user.Role,
            user.IsAdmin, user.OrganizationId, user.Department, user.Position,
            user.TeamMemberNumber, user.ManagerId, user.LineManagerName,
            user.ProviderSubject, user.ProviderIssuer,
            user.LocalAuthEnabled, user.PasswordEnrollmentRequired,
            user.StaffBranchCode, user.StaffEmploymentStatus,
            user.StaffEmploymentType, user.StaffProfileSyncedAt, user.StaffTerminationDate);
    }
}

[ApiController]
[Route("api/local/{action}")]
public class LocalAuthController : ControllerBase
{
    // Non-production only — production startup rejects these routes.
    [HttpPost("start")]
    [HttpPost("forgot-password")]
    [HttpPost("verify")]
    [HttpPost("enroll")]
    [HttpPost("forgot-password/verify")]
    public ActionResult<AuthMeResponse> Start([FromBody] LocalAuthRequest request)
    {
        if (!appEnvironmentIsProduction())
        {
            return Ok(new AuthMeResponse(0, null, null, null, false, null, null, null, null, false, false, null, null, null, false, false, null, null, null, null, null, null));
        }

        // Placeholder implementation — real flow ported from Node endpoints.
        return Ok(new AuthMeResponse(-1, null, null, null, false, null, null, null, null, false, false, null, null, null, false, false, null, null, null, null, null, null));
    }

    [HttpPost("forgot-password/verify")]
    public ActionResult<AuthMeResponse> Verify([FromBody] LocalAuthChallenge challenge)
    {
        // Placeholder
        return Ok(new AuthMeResponse(-2, null, null, null, false, null, null, null, null, false, false, null, null, null, false, false, null, null, null, null, null, null));
    }
}

internal record LocalAuthRequest(string employeeCode, string password = "");
internal record LocalAuthChallenge(string challengeId, DateTime expiresAt, string maskedEmail);
internal record LocalAuthTokenResponse(string token, bool requiresEnrollment);
