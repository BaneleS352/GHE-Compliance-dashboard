using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Backend.Security;

/// <summary>
/// Resolves the authenticated provider identity (validated `oid` claim) to
/// the local GHE user row. Email/role claims are never used as the authority
/// for local permissions (see plan §3 "Verified auth boundary").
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
    public async Task<CurrentUser> RequireUserAsync(CancellationToken cancellationToken = default)
    {
        return await FindUserAsync(cancellationToken)
            ?? throw new Database.DomainException(StatusCodes.Status401Unauthorized, "unauthenticated_identity");
    }

    public async Task<CurrentUser?> FindUserAsync(CancellationToken cancellationToken = default)
    {
        var principal = httpContextAccessor.HttpContext?.User;
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        var objectId = principal.FindFirst("oid")?.Value
            ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(objectId))
        {
            return null;
        }

        var user = await userLookup.ResolveByProviderSubjectAsync(objectId, cancellationToken);
        if (user is null || !user.IsActive)
        {
            return null;
        }

        return user;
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
        string.Equals(user.Role, AdminRole, StringComparison.Ordinal);

    public static bool IsApprover(CurrentUser user) =>
        string.Equals(user.Role, ApproverRole, StringComparison.Ordinal);

    public static bool IsTeamMember(CurrentUser user) =>
        string.Equals(user.Role, TeamMemberRole, StringComparison.Ordinal);

    public static bool IsAdminOrApprover(CurrentUser user) => IsAdmin(user) || IsApprover(user);

    /// <summary>Organization boundary: denies mismatch only when both caller
    /// and record have non-null organization IDs and the caller is not an
    /// admin. Null/global cases must stay explicit (plan §6.1).</summary>
    public static bool IsOutsideOrganizationScope(CurrentUser user, long? recordOrganizationId)
    {
        if (IsAdmin(user))
        {
            return false;
        }

        if (user.OrganizationId is null)
        {
            // Global users follow route-specific rules; lifecycle mutations
            // treat them as outside tenant-scoped records.
            return recordOrganizationId is not null;
        }

        if (recordOrganizationId is null)
        {
            return false;
        }

        return !string.Equals(
            user.OrganizationId,
            recordOrganizationId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    public static void RequireAdmin(CurrentUser user)
    {
        if (!IsAdmin(user))
        {
            throw new Database.DomainException(StatusCodes.Status403Forbidden, "admin_only");
        }
    }

    public static void RequireAdminOrApprover(CurrentUser user)
    {
        if (!IsAdminOrApprover(user))
        {
            throw new Database.DomainException(StatusCodes.Status403Forbidden, "admin_or_approver_only");
        }
    }
}
