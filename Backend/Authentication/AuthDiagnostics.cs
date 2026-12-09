using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Backend.Authentication;

/// <summary>
/// Structured authentication diagnostics with a fixed, allow-listed
/// vocabulary (stage / outcome / reason). Never include token text, claims,
/// user identifiers, email addresses, or raw provider messages: the request ID
/// is the only correlation value.
/// </summary>
internal static class AuthDiagnostics
{
    public const string StageBearerHeader = "bearer_header";
    public const string StageTokenValidation = "token_validation";
    public const string StageLocalIdentityLookup = "local_identity_lookup";
    public const string StageStaffProfileSync = "staff_profile_sync";
    public const string StageAuthentication = "authentication";

    public const string OutcomeSuccess = "success";
    public const string OutcomeFailure = "failure";

    public static void Log(HttpContext context, string stage, string outcome, string reason)
    {
        // Unit-test hosts construct a bare DefaultHttpContext without
        // request services; diagnostics must never affect the outcome.
        var logger = context.RequestServices?.GetService<ILoggerFactory>()
            ?.CreateLogger("Backend.Authentication");
        logger?.LogInformation(
            "Auth {Stage} {Outcome} {Reason} RequestId={RequestId}",
            stage,
            outcome,
            reason,
            context.TraceIdentifier);
    }

    public static void Log(ILogger logger, string stage, string outcome, string reason, string requestId)
    {
        logger.LogInformation(
            "Auth {Stage} {Outcome} {Reason} RequestId={RequestId}",
            stage,
            outcome,
            reason,
            requestId);
    }
}
