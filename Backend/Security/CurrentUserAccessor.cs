using System.Security.Claims;
using Microsoft.AspNetCore.HttpContext;

namespace Backend.Security;

public sealed class CurrentUserAccessor : IUserAccessor
{
    public string? GetUserId(HttpContext context) => null;
    public string? GetOrganizationId(HttpContext context) => null;
    public bool IsAdmin(HttpContext context) => false;
}

public interface IUserAccessor
{
    string? GetUserId(HttpContext context);
    string? GetOrganizationId(HttpContext context);
    bool IsAdmin(HttpContext context);
}