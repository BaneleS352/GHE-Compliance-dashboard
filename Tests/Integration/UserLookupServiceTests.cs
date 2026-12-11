using Backend.Services;
using Microsoft.Extensions.Configuration;
using Tests.Support;

namespace Tests.Integration;

/// <summary>
/// Identity lookup boundary: provider subjects resolve only with the exact
/// persisted issuer, and local-auth ids resolve only for enabled, active,
/// fully enrolled accounts. Department and manager names come from the joins.
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed class UserLookupServiceTests : PostgresFixture
{
    private const string Issuer = "https://login.test/ghe";
    private const long LocalId = 98401;
    private const long EnrollmentPendingId = 98402;
    private const long DisabledId = 98403;
    private const long ManagerId = 98404;

    protected override string DatabaseName => "ghe_dotnet_user_lookup";

    [OneTimeSetUp]
    public async Task SeedAsync()
    {
        await ExecuteAsync("""
            INSERT INTO "Organization" (id, name, "shortCode", "updatedAt")
            VALUES (98301, 'Lookup Org', 'LK', now());
            INSERT INTO "Department" (id, "organizationId", name, "updatedAt")
            VALUES (98410, 98301, 'Marketing', now());
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position,
                                "organizationId", "departmentId", "managerId", "isActive",
                                "localAuthEnabled", "passwordHash", "passwordEnrollmentRequired",
                                "providerSubject", "providerIssuer", "updatedAt")
            VALUES
                (98404, 'Lookup Manager', 'lookup.manager@verify.test', 'approver', 'LK-4', 'Line Manager',
                 98301, 98410, NULL, true, false, NULL, false, NULL, NULL, now()),
                (98401, 'Lookup User', 'lookup.user@verify.test', 'teamMember', 'LK-1', 'Analyst',
                 98301, 98410, 98404, true, true, 'hash', false, 'subject-linked', 'https://login.test/ghe', now()),
                (98402, 'Enrollment Pending', 'lookup.pending@verify.test', 'teamMember', 'LK-2', 'Analyst',
                 98301, 98410, NULL, true, true, NULL, true, NULL, NULL, now()),
                (98403, 'Disabled User', 'lookup.disabled@verify.test', 'teamMember', 'LK-3', 'Analyst',
                 98301, 98410, NULL, false, true, 'hash', false, NULL, NULL, now());
            """);
    }

    private UserLookupService Lookup() => new(
        DataSource,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OIDC_ISSUER"] = Issuer,
        }).Build());

    [Test]
    public async Task Provider_subject_resolves_only_with_the_exact_issuer()
    {
        var user = await Lookup().ResolveByProviderSubjectAsync("subject-linked", CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(user, Is.Not.Null);
            Assert.That(user!.Department, Is.EqualTo("Marketing"));
            Assert.That(user.LineManagerName, Is.EqualTo("Lookup Manager"));
        });
    }

    [Test]
    public async Task Provider_subject_with_a_different_issuer_is_unknown()
    {
        var lookup = new UserLookupService(
            DataSource,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OIDC_ISSUER"] = "https://other-tenant.example.test",
            }).Build());
        Assert.That(await lookup.ResolveByProviderSubjectAsync("subject-linked", CancellationToken.None), Is.Null);
    }

    [Test]
    public async Task Local_auth_id_requires_an_active_fully_enrolled_account()
    {
        var lookup = Lookup();
        var valid = await lookup.ResolveByLocalAuthIdAsync(LocalId, CancellationToken.None);
        var enrollmentPending = await lookup.ResolveByLocalAuthIdAsync(EnrollmentPendingId, CancellationToken.None);
        var disabled = await lookup.ResolveByLocalAuthIdAsync(DisabledId, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(valid, Is.Not.Null);
            Assert.That(enrollmentPending, Is.Null);
            Assert.That(disabled, Is.Null);
        });
    }
}
