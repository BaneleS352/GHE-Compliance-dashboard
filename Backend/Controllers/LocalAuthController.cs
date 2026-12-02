using Microsoft.AspNetCore.Mvc;

namespace Backend.Controllers;

[ApiController]
[Route("api/local/{action}")]
public class LocalAuthController : ControllerBase
{
    [HttpPost("start")]
    public ActionResult(LocalAuthRequest request)
    {
        return Ok(new AuthMeResponse(-1, null, null, null, false, null, null, null, null, false, false, null, null, null, false, false, null, null, null, null, null, null));
    }

    [HttpPost("forgot-password/verify")]
    public ActionResult(LocalAuthChallenge challenge)
    {
        return Ok(new AuthMeResponse(-2, null, null, null, false, null, null, null, null, false, false, null, null, null, false, false, null, null, null, null, null, null));
    }
}

internal record LocalAuthRequest(string employeeCode, string password = "");
internal record LocalAuthChallenge(string challengeId, DateTime expiresAt, string maskedEmail);
internal record AuthMeResponse(long id, string name, string email, string role,
    bool isAdmin, string? orgId, string? dept, string? position,
    string? teamMemberNumber, long mgrId, string? lineManagerName,
    string? providerSubject, string? providerIssuer,
    bool localAuthEnabled, bool passwordEnrollmentRequired,
    string? staffBranchCode, string? staffEmploymentStatus,
    string? staffEmploymentType, DateTime? staffProfileSyncedAt,
    DateTime? staffTerminationDate);
