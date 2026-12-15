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
                (98404, 'Lookup Manager', 'lookup.manager@verify.test', 'teamMember', 'LK-4', 'Line Manager',
                 98301, 98410, NULL, true, false, NULL, false, 'subject-manager', 'https://login.test/ghe', now()),
                (98401, 'Lookup User', 'lookup.user@verify.test', 'teamMember', 'LK-1', 'Analyst',
                 98301, 98410, 98404, true, true, 'hash', false, 'subject-linked', 'https://login.test/ghe', now()),
                (98402, 'Enrollment Pending', 'lookup.pending@verify.test', 'teamMember', 'LK-2', 'Analyst',
                 98301, 98410, NULL, true, true, NULL, true, NULL, NULL, now()),
                (98403, 'Disabled User', 'lookup.disabled@verify.test', 'teamMember', 'LK-3', 'Analyst',
                 98301, 98410, NULL, false, true, 'hash', false, 'subject-disabled', 'https://login.test/ghe', now()),
                (98405, 'Configured HR', 'lookup.hr@verify.test', 'teamMember', 'HR-1', 'HR Manager',
                 98301, 98410, NULL, true, false, NULL, false, 'subject-hr', 'https://login.test/ghe', now()),
                (98406, 'Configured Admin', 'lookup.admin@verify.test', 'teamMember', 'ADM-1', 'Analyst',
                 98301, 98410, NULL, true, false, NULL, false, 'subject-admin', 'https://login.test/ghe', now()),
                (98407, 'Manager With Inactive Report', 'lookup.manager.inactive.report@verify.test', 'teamMember', 'LK-7', 'Line Manager',
                 98301, 98410, NULL, true, false, NULL, false, 'subject-manager-inactive-report', 'https://login.test/ghe', now()),
                (98408, 'Inactive Report', 'lookup.inactive.report@verify.test', 'teamMember', 'LK-8', 'Analyst',
                 98301, 98410, 98407, false, false, NULL, false, 'subject-inactive-report', 'https://login.test/ghe', now());
            """);
    }

    private UserLookupService Lookup(string hrCode = "HR-1", string adminCodes = " ADM-1, ADM-2 ") => new(
        DataSource,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OIDC_ISSUER"] = Issuer,
            ["HR_APPROVER_EMPLOYEE_CODE"] = hrCode,
            ["ADMIN_EMPLOYEE_CODES"] = adminCodes,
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
            Assert.That(user.IsApprover, Is.False);
        });
    }

    [Test]
    public async Task Salary_manager_is_an_effective_approver_without_stored_role_change()
    {
        var manager = await Lookup().ResolveByProviderSubjectAsync("subject-manager", CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(manager, Is.Not.Null);
            Assert.That(manager!.Role, Is.EqualTo("teamMember"));
            Assert.That(manager.IsApprover, Is.True);
        });
    }

    [Test]
    public async Task User_with_only_inactive_reports_is_not_an_effective_salary_manager_approver()
    {
        var manager = await Lookup().ResolveByProviderSubjectAsync(
            "subject-manager-inactive-report", CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(manager, Is.Not.Null);
            Assert.That(manager!.Role, Is.EqualTo("teamMember"));
            Assert.That(manager.IsApprover, Is.False);
        });
    }

    [Test]
    public async Task Configured_hr_employee_code_grants_approver_access_only_on_an_active_match()
    {
        var lookup = Lookup();
        var configured = await lookup.ResolveByProviderSubjectAsync("subject-hr", CancellationToken.None);
        var unrelated = await new UserLookupService(DataSource,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OIDC_ISSUER"] = Issuer,
                ["HR_APPROVER_EMPLOYEE_CODE"] = "NOT-HR-1",
            }).Build()).ResolveByProviderSubjectAsync("subject-hr", CancellationToken.None);
        var inactive = await lookup.ResolveByProviderSubjectAsync("subject-disabled", CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(configured, Is.Not.Null);
            Assert.That(configured!.Role, Is.EqualTo("teamMember"));
            Assert.That(configured.IsApprover, Is.True);
            Assert.That(unrelated!.IsApprover, Is.False);
            Assert.That(inactive!.IsApprover, Is.False);
        });
    }

    [Test]
    public async Task Admin_employee_code_list_is_trimmed_case_insensitive_and_does_not_promote_role()
    {
        var admin = await Lookup(adminCodes: " adm-1, ADM-2 ")
            .ResolveByProviderSubjectAsync("subject-admin", CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(admin, Is.Not.Null);
            Assert.That(admin!.Role, Is.EqualTo("teamMember"));
            Assert.That(admin.IsAdmin, Is.True);
            Assert.That(admin.IsApprover, Is.False);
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
