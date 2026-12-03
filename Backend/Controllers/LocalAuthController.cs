using Backend.Authentication;
using Backend.Contracts;
using Backend.Database;
using Backend.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Backend.Controllers;

/// <summary>
/// Local employee authentication (nonproduction only; plan §Stage 1).
/// Every route returns 404 when LOCAL_AUTH_ENABLED is absent, and the
/// `local-auth` IP limiter (10 attempts / 15 minutes) guards start and
/// verify endpoints. Production startup rejects local auth entirely.
/// </summary>
[ApiController]
[Route("api/auth/local")]
[EnableRateLimiting("local-auth")]
[AllowAnonymous]
public sealed class LocalAuthController(
    LocalAuthService localAuth,
    HisStaffProvisioningService provisioning) : ControllerBase
{
    private bool RouteEnabled => localAuth.Enabled;

    [HttpPost("start")]
    public async Task<ActionResult<LocalAuthChallengeIssued>> Start(
        [FromBody] LocalAuthStartRequest request, CancellationToken cancellationToken)
    {
        if (!RouteEnabled)
        {
            return NotFound(new { error = "Not found" });
        }

        try
        {
            var challenge = await localAuth.StartAsync(request.EmployeeCode, request.Password, provisioning, cancellationToken);
            return Accepted(new
            {
                challengeId = challenge.ChallengeId,
                expiresAt = challenge.ExpiresAt,
                emailHint = challenge.EmailHint,
            });
        }
        catch (HisStaffProvisioningService.StaffProvisioningException failure)
            when (provisioning.IsTemporaryFailure(failure.Reason))
        {
            throw DomainException.Unavailable(
                "his_unavailable", "HIS lookup is unavailable. Please try again later.");
        }
        catch (HisStaffProvisioningService.StaffProvisioningException)
        {
            throw DomainException.Unauthorized(
                "his_not_matched", "Employee code could not be matched to an eligible HIS profile.");
        }
    }

    [HttpPost("forgot-password")]
    public async Task<ActionResult<LocalAuthResetRequested>> ForgotPassword(
        [FromBody] LocalAuthForgotPasswordRequest request, CancellationToken cancellationToken)
    {
        if (!RouteEnabled)
        {
            return NotFound(new { error = "Not found" });
        }

        var result = await localAuth.ForgotPasswordAsync(request.EmployeeCode, cancellationToken);
        return Accepted(new { message = result.Message, challengeId = result.ChallengeId });
    }

    [HttpPost("forgot-password/verify")]
    public async Task<IActionResult> CompletePasswordReset(
        [FromBody] LocalAuthResetVerifyRequest request, CancellationToken cancellationToken)
    {
        if (!RouteEnabled)
        {
            return NotFound(new { error = "Not found" });
        }

        var token = await localAuth.CompletePasswordResetAsync(
            request.ChallengeId, request.Code, request.NewPassword, cancellationToken);
        // Frontend contract: LocalAuthSession { accessToken }.
        return Ok(new { accessToken = token });
    }

    [HttpPost("verify")]
    public async Task<IActionResult> Verify(
        [FromBody] LocalAuthVerifyRequest request, CancellationToken cancellationToken)
    {
        if (!RouteEnabled)
        {
            return NotFound(new { error = "Not found" });
        }

        var result = await localAuth.VerifyAsync(request.ChallengeId, request.Code, cancellationToken);
        if (result.EnrollmentRequired)
        {
            return Ok(new { enrollmentRequired = true, enrollmentToken = result.EnrollmentToken });
        }

        return Ok(new { accessToken = result.AccessToken });
    }

    [HttpPost("enroll")]
    public async Task<IActionResult> Enroll(
        [FromBody] LocalAuthEnrollRequest request, CancellationToken cancellationToken)
    {
        if (!RouteEnabled)
        {
            return NotFound(new { error = "Not found" });
        }

        var token = await localAuth.EnrollAsync(request.EnrollmentToken, request.NewPassword, cancellationToken);
        // Frontend contract: LocalAuthSession { accessToken }.
        return Ok(new { accessToken = token });
    }
}

public sealed record LocalAuthStartRequest(string? EmployeeCode, string? Password);

public sealed record LocalAuthForgotPasswordRequest(string? EmployeeCode);

public sealed record LocalAuthResetVerifyRequest(string? ChallengeId, string? Code, string? NewPassword);

public sealed record LocalAuthVerifyRequest(string? ChallengeId, string? Code);

public sealed record LocalAuthEnrollRequest(string? EnrollmentToken, string? NewPassword);
