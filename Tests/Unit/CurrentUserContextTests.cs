using System.Security.Claims;
using Backend.Security;
using Microsoft.AspNetCore.Http;

namespace Tests.Unit;

[Category("Unit")]
public sealed class CurrentUserContextTests
{
    [Test]
    public async Task Local_token_uses_current_database_role_instead_of_signed_role_claim()
    {
        var lookup = new StubUserLookup
        {
            LocalUser = new CurrentUser
            {
                Id = 42,
                Role = UserAccessPolicy.TeamMemberRole,
                IsActive = true,
                IsAdmin = false,
                LocalAuthEnabled = true,
            },
        };
        var context = CreateContext(lookup, new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("iss", Backend.Authentication.LocalTokenIssuer.LocalIssuer),
            new Claim("oid", "42"),
            new Claim(ClaimTypes.Role, UserAccessPolicy.AdminRole),
        ], "LocalBearer")));

        var user = await context.FindUserAsync();

        Assert.That(user?.Role, Is.EqualTo(UserAccessPolicy.TeamMemberRole));
        Assert.That(user?.IsAdmin, Is.False);
        Assert.That(lookup.LocalUserId, Is.EqualTo(42));
        Assert.That(lookup.ProviderSubject, Is.Null);
    }

    [Test]
    public async Task Local_token_is_rejected_when_database_account_is_unavailable()
    {
        var lookup = new StubUserLookup();
        var context = CreateContext(lookup, new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("iss", Backend.Authentication.LocalTokenIssuer.LocalIssuer),
            new Claim("oid", "42"),
        ], "LocalBearer")));

        var user = await context.FindUserAsync();

        Assert.That(user, Is.Null);
        Assert.That(lookup.LocalUserId, Is.EqualTo(42));
    }

    private static CurrentUserContext CreateContext(IUserLookup lookup, ClaimsPrincipal principal)
    {
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { User = principal },
        };
        return new CurrentUserContext(accessor, lookup);
    }

    private sealed class StubUserLookup : IUserLookup
    {
        public CurrentUser? LocalUser { get; init; }
        public long? LocalUserId { get; private set; }
        public string? ProviderSubject { get; private set; }

        public Task<CurrentUser?> ResolveByProviderSubjectAsync(
            string providerSubject, CancellationToken cancellationToken = default)
        {
            ProviderSubject = providerSubject;
            return Task.FromResult<CurrentUser?>(null);
        }

        public Task<CurrentUser?> ResolveByLocalAuthIdAsync(
            long userId, CancellationToken cancellationToken = default)
        {
            LocalUserId = userId;
            return Task.FromResult(LocalUser);
        }
    }
}
