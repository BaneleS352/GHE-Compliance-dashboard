using System.Security.Claims;
using Microsoft.AspNetCore.HttpContext;

namespace Backend.Security;

public sealed class CurrentUserResolver : ICurrentUserResolver
{
    private readonly IUserLookup _userLookup;
    private readonly IUserService _userService;

    public CurrentUserResolver(IUserLookup userLookup, IUserService userService)
    {
        _userLookup = userLookup;
        _userService = userService;
    }

    public CurrentUser Resolve(System.Security.Claims.ClaimsPrincipal principal)
    {
        if (principal == null)
            throw new UnauthorizedAccessException("No authenticated principal");

        var objectId = principal.FindFirst("oid")?.Value ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(objectId))
            throw new UnauthorizedAccessException("Missing subject claim");

        var localUser = _userLookup.ResolveByProviderSubject(objectId);
        return localUser;
    }
}