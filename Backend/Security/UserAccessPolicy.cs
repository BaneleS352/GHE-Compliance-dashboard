using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Backend.Security;

/// <summary>
/// Resolves the authenticated provider identity (validated `oid` claim) to
/// the local GHE user row. The persisted issuer must equal the configured
/// issuer and the subject must match; email/role claims are never the
/// authority for local permissions (plan §Stage 1).
/// </summary>
public interface ICurrentUserContext
{
    Task<CurrentUser> RequireUserAsync(CancellationToken cancellationToken = default);
    Task<CurrentUser?> FindUserAsync(CancellationToken cancellationToken = default);
}

public sealed class CurrentUserContext(
    IHttpContextAccessor httpContextAccessor,
    IUserLookup userLookup) : ICurrentUserContext
{
    /// <summary>Node auth-middleware parity for the identity lookup:
    /// 401 when the token itself is unusable, 403 when the application
    /// account is not provisioned or disabled, 503 when the lookup store is
    /// unavailable. Node: `routes/../middleware/auth.ts` authenticate().</summary>
    public async Task<CurrentUser> RequireUserAsync(CancellationToken cancellationToken = default)
    {
        var context = httpContextAccessor.HttpContext;
        var principal = context?.User;
        if (principal?.Identity?.IsAuthenticated != true)
        {
            Log(context, Authentication.AuthDiagnostics.StageBearerHeader, "missing_or_malformed");
            throw new Database.DomainException(StatusCodes.Status401Unauthorized, "unauthenticated_identity");
        }

        var objectId = principal.FindFirst("oid")?.Value
            ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(objectId))
        {
            Log(context, Authentication.AuthDiagnostics.StageTokenValidation, "oid_missing");
            throw new Database.DomainException(StatusCodes.Status401Unauthorized, "unauthenticated_identity");
        }

        try
        {
            // Local dev tokens (issuer `ghe-local`) are cryptographically
            // validated by LocalBearer, but their role/profile claims are not
            // authorization data. Re-load the active local account so role
            // changes, disablement, and required enrollment take effect now.
            if (principal.FindFirst("iss")?.Value == Authentication.LocalTokenIssuer.LocalIssuer)
            {
                if (!long.TryParse(objectId, out var localId))
                {
                    Log(context, Authentication.AuthDiagnostics.StageTokenValidation, "oid_invalid");
                    throw new Database.DomainException(StatusCodes.Status401Unauthorized, "unauthenticated_identity");
                }

                var localUser = await userLookup.ResolveByLocalAuthIdAsync(localId, cancellationToken);
                if (localUser is null)
                {
                    Log(context, Authentication.AuthDiagnostics.StageLocalIdentityLookup, "local_account_unavailable");
                    throw new Database.DomainException(
                        StatusCodes.Status403Forbidden, "local_account_unavailable",
                        "Local account is not provisioned or is disabled");
                }

                LogSuccess(context);
                return localUser;
            }

            var user = await userLookup.ResolveByProviderSubjectAsync(objectId, cancellationToken);
            if (user is null)
            {
                Log(context, Authentication.AuthDiagnostics.StageLocalIdentityLookup, "identity_not_provisioned");
                throw new Database.DomainException(
                    StatusCodes.Status403Forbidden, "identity_not_provisioned",
                    "Authenticated user is not provisioned in the application");
            }

            if (!user.IsActive)
            {
                Log(context, Authentication.AuthDiagnostics.StageLocalIdentityLookup, "account_disabled");
                throw new Database.DomainException(
                    StatusCodes.Status403Forbidden, "account_disabled",
                    "Application account is disabled");
            }

            LogSuccess(context);
            return user;
        }
        catch (Npgsql.NpgsqlException)
        {
            Log(context, Authentication.AuthDiagnostics.StageLocalIdentityLookup, "database_unavailable");
            // Sanitized: no connection detail or credentials in the response.
            throw new Database.DomainException(
                StatusCodes.Status503ServiceUnavailable, "auth_unavailable", "Auth service unavailable");
        }
    }

    private static void LogSuccess(HttpContext? context) =>
        Log(context, Authentication.AuthDiagnostics.StageAuthentication, "user_resolved", success: true);

    private static void Log(HttpContext? context, string stage, string reason, bool success = false)
    {
        if (context is not null)
        {
            Authentication.AuthDiagnostics.Log(
                context, stage,
                success ? Authentication.AuthDiagnostics.OutcomeSuccess : Authentication.AuthDiagnostics.OutcomeFailure,
                reason);
        }
    }

    public async Task<CurrentUser?> FindUserAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await RequireUserAsync(cancellationToken);
        }
        catch (Database.DomainException)
        {
            return null;
        }
    }
}

/// <summary>
/// Role gates and record-level scope checks reused by declarations, files,
/// reports, and workflows (plan §6.1 authorization matrix).
/// </summary>
public sealed class UserAccessPolicy
{
    public const string AdminRole = "admin";
    public const string ApproverRole = "approver";
    public const string TeamMemberRole = "teamMember";

    /// <summary>UI labels accepted by the admin list filter, mapped to the
    /// stored role values (Node `roleMap`).</summary>
    public static readonly IReadOnlyDictionary<string, string> RoleLabelMap =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Administrator"] = AdminRole,
            ["Approver"] = ApproverRole,
            ["Team Member"] = TeamMemberRole,
        };

    public static bool IsAdmin(CurrentUser user) =>
        user.IsAdmin || string.Equals(user.Role, AdminRole, StringComparison.Ordinal);

    public static bool IsApprover(CurrentUser user) =>
        user.IsApprover || string.Equals(user.Role, ApproverRole, StringComparison.Ordinal);

    public static bool IsTeamMember(CurrentUser user) =>
        string.Equals(user.Role, TeamMemberRole, StringComparison.Ordinal);

    public static bool IsAdminOrApprover(CurrentUser user) => IsAdmin(user) || IsApprover(user);

    /// <summary>Organization boundary (Node `isOutsideOrganizationScope`):
    /// denies a mismatch only when both caller and record have non-null
    /// organization IDs and the caller is not an admin. Null/global cases are
    /// handled by route-specific rules (plan §6.1).</summary>
    public static bool IsOutsideOrganizationScope(CurrentUser user, long? recordOrganizationId)
    {
        if (IsAdmin(user))
        {
            return false;
        }

        if (user.OrganizationId is null || recordOrganizationId is null)
        {
            return false;
        }

        return !string.Equals(
            user.OrganizationId,
            recordOrganizationId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    /// <summary>Node `authorize("admin")` parity: 403 with the established
    /// client-facing body { error: "Insufficient permissions" }.</summary>
    public static void RequireAdmin(CurrentUser user)
    {
        if (!IsAdmin(user))
        {
            throw new Database.DomainException(
                StatusCodes.Status403Forbidden, "admin_only", "Insufficient permissions");
        }
    }

    /// <summary>Node `authorize("admin", "approver")` parity.</summary>
    public static void RequireAdminOrApprover(CurrentUser user)
    {
        if (!IsAdminOrApprover(user))
        {
            throw new Database.DomainException(
                StatusCodes.Status403Forbidden, "admin_or_approver_only", "Insufficient permissions");
        }
    }
}
