using System.Security.Claims;
using System.Threading;

namespace Backend.Security;

public interface ICurrentUserResolver
{
    Task<CurrentUser> ResolveAsync(ClaimsPrincipal? principal, CancellationToken cancellationToken = default);
}

public sealed class CurrentUserResolver(IUserLookup userLookup) : ICurrentUserResolver
{
    public async Task<CurrentUser> ResolveAsync(
        ClaimsPrincipal? principal,
        CancellationToken cancellationToken = default)
    {
        if (principal == null)
            throw new UnauthorizedAccessException("No authenticated principal");

        var objectId = principal.FindFirst("oid")?.Value
                    ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        if (string.IsNullOrWhiteSpace(objectId))
            throw new UnauthorizedAccessException("Missing subject claim");

        var localUser = await userLookup.ResolveByProviderSubjectAsync(objectId, cancellationToken)
            ?? throw new UnauthorizedAccessException("Unprovisioned identity");

        return localUser;
    }
}