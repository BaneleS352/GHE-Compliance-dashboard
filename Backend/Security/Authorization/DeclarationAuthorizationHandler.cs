using Microsoft.AspNetCore.Authorization;
using Npgsql;

namespace Backend.Security.Authorization;

/// <summary>
/// Evaluates declaration access against the current caller using the same
/// rules as the Node source: owner, organization boundary, and line-manager
/// department scope. Must be invoked while holding a PostgreSQL row lock on
/// the declaration (FOR UPDATE) for stale-state enforcement.
/// </summary>
public sealed class DeclarationAuthorizationHandler
{
    public const string OperationRead = "Read";
    public const string OperationWrite = "Write";
    public const string OperationDelete = "Delete";
    public const string OperationSubmit = "Submit";
    public const string OperationStatus = "Status";

    public Task HandleAsync(
        AuthorizationHandlerContext context,
        OperationContext operationContext,
        CancellationToken cancellationToken)
    {
        var userId = CurrentUserAccessor.GetUserId(context.HttpContext);
        var userOrganizationId = CurrentUserAccessor.GetOrganizationId(context.HttpContext);
        var isAdmin = CurrentUserAccessor.IsAdmin(context.HttpContext);

        if (isAdmin)
        {
            return Task.CompletedTask;
        }

        var user = context.HttpContext.RequestServices.GetRequiredService<Backend.Services.UserService>()
            .Resolve(userId);
        if (user is null)
        {
            context.Fail(new AuthorizationFailure("unknown-user"));
            return Task.CompletedTask;
        }

        if (user.OrganizationId is null)
        {
            // Global users retain cross-organization visibility only where the
            // Node access matrix explicitly permits it; default deny for
            // tenant-scoped operations.
            context.Fail(new AuthorizationFailure("no-organization"));
            return Task.CompletedTask;
        }

        var scopeId = user.OrganizationId;
        var declaration = operationContext.Declaration!;
        if (declaration.OrganizationId is not null && declaration.OrganizationId.Value != scopeId)
        {
            context.Fail(new AuthorizationFailure("outside-organization"));
            return Task.CompletedTask;
        }

        var allowed = DeclarationScope.Allows(
            user.Department,
            declaration.DeclarationDepartment,
            user.ManagerId,
            user.LineManagerUserId);
        if (!allowed)
        {
            context.Fail(new AuthorizationFailure("outside-department"));
            return Task.CompletedTask;
        }

        if (operationContext.RequiresOwnership && !AuthorizationHelpers.IsOwner(
            user.Id, operationContext.CurrentUserId, operationContext.IsAdmin))
        {
            context.Fail(new AuthorizationFailure("not-owner"));
        }

        return Task.CompletedTask;
    }
}

/// <summary>Machine-readable denial codes used for stable error mapping.</summary>
public sealed record AuthorizationFailure(string Code);

/// <summary>Typed operation context for declarative authorization checks.</summary>
public sealed class OperationContext
{
    public long DeclarationPk { get; init; }
    public long? OrganizationId { get; init; }
    public long? DepartmentId { get; init; }
    public string? DeclarationDepartment { get; init; }
    public long CurrentUserId { get; init; }
    public bool IsAdmin { get; init; }
    public long? UserId { get; init; }
    public string? ManagerId { get; init; }
    public bool RequiresOwnership { get; init; }
    public required Backend.Models.DeclarationDeclaration Declaration { get; init; }
}

/// <summary>Static policy predicates mirroring the Node access helpers.</summary>
public static class DeclarationScope
{
    public static bool Allows(
        string? callerDepartment,
        string? declarationDepartment,
        string? managerId,
        string? lineManagerUserId)
    {
        // Line-manager department check applies when caller is the resolved
        // manager of the declaration declarer.
        if (!string.IsNullOrEmpty(managerId) && !string.IsNullOrEmpty(lineManagerUserId) &&
            !string.Equals(callerDepartment, declarationDepartment, StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    public static bool IsOwner(long userId, long currentUserId, bool isAdmin)
    {
        return isAdmin || userId == currentUserId;
    }
}

/// <summary>Internal user projection used by policies (avoids leaking persistence details).</summary>
public sealed class SecurityUser
{
    public long Id { get; init; }
    public string? Department { get; init; }
    public string? LineManagerUserId { get; init; }
}
