using Tests.Support;
using System.Text.Json;
using Backend.Contracts;
using Backend.Database;
using Backend.Services;
using Microsoft.Extensions.Configuration;

namespace Tests.Integration;

/// <summary>
/// Admin user-management contracts: creation validation and department
/// resolution, update guards (last active administrator), deletion guards
/// (last admin, pending approval work), and provider identity linking with
/// audit rows.
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed class AdminUserServiceTests : PostgresFixture
{
    private const long OrgId = 96801;
    private const long DepartmentId = 96901;
    private const long AdminId = 97001;
    private const long SecondAdminId = 97002;
    private const long PlainUserId = 97003;
    private const long ManagerId = 97004;
    private const long OtherOrgId = 96802;

    protected override string DatabaseName => "ghe_dotnet_admin_users";

    [OneTimeSetUp]
    public async Task SeedAsync()
    {
        await ExecuteAsync("""
            INSERT INTO "Organization" (id, name, "shortCode", "updatedAt")
            VALUES (96801, 'Admin Org', 'AO', now()), (96802, 'Other Admin Org', 'AO2', now());
            INSERT INTO "Department" (id, "organizationId", name, "updatedAt")
            VALUES (96901, 96801, 'Marketing', now());
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position,
                                "organizationId", "departmentId", "isActive", "updatedAt")
            VALUES
                (97001, 'Admin One', 'admin.one@verify.test', 'admin', 'AO-1', 'Administrator', 96801, 96901, true, now()),
                (97002, 'Admin Two', 'admin.two@verify.test', 'admin', 'AO-2', 'Administrator', 96801, 96901, true, now()),
                (97003, 'Plain User', 'plain@verify.test', 'teamMember', 'AO-3', 'Analyst', 96801, 96901, true, now()),
                (97004, 'Manager User', 'manager@verify.test', 'approver', 'AO-4', 'Line Manager', 96801, 96901, true, now());
            """);
    }

    [TearDown]
    public async Task ResetUsersAsync()
    {
        // Re-create rather than only reset: one test deletes a fixture user,
        // and NUnit does not guarantee test order.
        await ExecuteAsync("""
            DELETE FROM "User" WHERE id NOT IN (97001, 97002, 97003, 97004);
            DELETE FROM "Department" WHERE id <> 96901;
            DELETE FROM "IdentityLinkAudit";
            DELETE FROM "WorkflowInstanceStep";
            DELETE FROM "WorkflowInstance";
            DELETE FROM "Declaration";

            INSERT INTO "Organization" (id, name, "shortCode", "updatedAt")
            VALUES (96801, 'Admin Org', 'AO', now()), (96802, 'Other Admin Org', 'AO2', now())
            ON CONFLICT (id) DO NOTHING;
            INSERT INTO "Department" (id, "organizationId", name, "updatedAt")
            VALUES (96901, 96801, 'Marketing', now())
            ON CONFLICT (id) DO NOTHING;
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position,
                                "organizationId", "departmentId", "isActive", "updatedAt")
            VALUES
                (97001, 'Admin One', 'admin.one@verify.test', 'admin', 'AO-1', 'Administrator', 96801, 96901, true, now()),
                (97002, 'Admin Two', 'admin.two@verify.test', 'admin', 'AO-2', 'Administrator', 96801, 96901, true, now()),
                (97003, 'Plain User', 'plain@verify.test', 'teamMember', 'AO-3', 'Analyst', 96801, 96901, true, now()),
                (97004, 'Manager User', 'manager@verify.test', 'approver', 'AO-4', 'Line Manager', 96801, 96901, true, now())
            ON CONFLICT (id) DO UPDATE SET
                role = EXCLUDED.role, "isActive" = true,
                "providerSubject" = NULL, "providerIssuer" = NULL,
                "organizationId" = EXCLUDED."organizationId",
                "departmentId" = EXCLUDED."departmentId",
                "managerId" = NULL, "updatedAt" = now();
            """);
    }

    private AdminUserService Users() => new(
        DataSource,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OIDC_ISSUER"] = "https://login.test/ghe",
        }).Build());

    [Test]
    public async Task Create_user_resolves_department_and_persists_the_row()
    {
        var created = await Users().CreateUserAsync(
            new CreateUserRequest(
                Name: "New Employee", Email: "New.Employee@verify.test", Role: "teamMember",
                Department: "New Department", TeamMemberNumber: "AO-9", Position: "Analyst",
                LineManager: Json("Manager User"), OrganizationId: OrgId),
            actorId: AdminId, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(created.Name, Is.EqualTo("New Employee"));
            Assert.That(created.Department, Is.EqualTo("New Department"));
            Assert.That(created.LineManager, Is.EqualTo("Manager User"));
        });
        Assert.That(await CountAsync("""SELECT count(*) FROM "Department" WHERE name = 'New Department'"""),
            Is.EqualTo(1), "the department is created in the organization");
    }

    [Test]
    public async Task Create_user_rejects_duplicate_email()
    {
        var error = Assert.ThrowsAsync<DomainException>(() => Users().CreateUserAsync(
            new CreateUserRequest("Dup", "plain@verify.test", "teamMember", null, "AO-9", "Analyst", null, OrgId),
            AdminId, CancellationToken.None));
        Assert.Multiple(() =>
        {
            Assert.That(error!.StatusCode, Is.EqualTo(409));
            Assert.That(error.ErrorCode, Is.EqualTo("duplicate_email"));
        });
    }

    [Test]
    public async Task Create_user_rejects_invalid_role_and_email()
    {
        var role = Assert.ThrowsAsync<DomainException>(() => Users().CreateUserAsync(
            new CreateUserRequest("Bad Role", "bad.role@verify.test", "superuser", null, "AO-9", "Analyst", null, OrgId),
            AdminId, CancellationToken.None));
        var email = Assert.ThrowsAsync<DomainException>(() => Users().CreateUserAsync(
            new CreateUserRequest("Bad Email", "not-an-email", "teamMember", null, "AO-9", "Analyst", null, OrgId),
            AdminId, CancellationToken.None));
        Assert.Multiple(() =>
        {
            Assert.That(role!.ErrorCode, Is.EqualTo("invalid_request"));
            Assert.That(email!.ErrorCode, Is.EqualTo("invalid_request"));
        });
    }

    [Test]
    public async Task Update_user_changes_role_and_manager()
    {
        var updated = await Users().UpdateUserAsync(
            PlainUserId,
            new UpdateUserRequest(
                Name: null, Email: null, Role: "approver", IsActive: null, Department: null,
                TeamMemberNumber: null, Position: null,
                LineManager: Json("Manager User"), OrganizationId: null),
            CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(updated.Role, Is.EqualTo("approver"));
            Assert.That(updated.LineManager, Is.EqualTo("Manager User"));
        });
    }

    [Test]
    public async Task Update_cannot_demote_the_last_active_admin()
    {
        await ExecuteAsync("""UPDATE "User" SET "isActive" = false WHERE id = 97002""");
        var error = Assert.ThrowsAsync<DomainException>(() => Users().UpdateUserAsync(
            97001,
            new UpdateUserRequest(null, null, "teamMember", null, null, null, null, null, null),
            CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("last_admin"));
    }

    [Test]
    public async Task Delete_cannot_remove_the_last_active_admin()
    {
        await ExecuteAsync("""UPDATE "User" SET "isActive" = false WHERE id = 97002""");
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Users().DeleteUserAsync(97001, CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("last_admin"));
    }

    [Test]
    public async Task Delete_is_guarded_while_an_assigned_step_is_pending()
    {
        await ExecuteAsync("""
            INSERT INTO "Declaration" (id, type, value, status, priority, "organizationId",
                                       "declarerUserId", "updatedAt")
            VALUES ('GHE-2026-800001', 'Gift', 100, 'Pending', 'Low', 96801, 97003, now());
            INSERT INTO "WorkflowInstance" ("declarationPk", "updatedAt")
            SELECT "declarationPk", now() FROM "Declaration" WHERE id = 'GHE-2026-800001';
            INSERT INTO "WorkflowInstanceStep"
                ("instanceId", "declarationPk", "stepOrder", role, label, "assigneeId", "assigneeName", status, "updatedAt")
            SELECT wi.id, wi."declarationPk", 1, 'lineManager', 'Line Manager Review', 97004, 'Manager User', 'pending', now()
            FROM "WorkflowInstance" wi
            JOIN "Declaration" d ON d."declarationPk" = wi."declarationPk"
            WHERE d.id = 'GHE-2026-800001';
            """);
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Users().DeleteUserAsync(97004, CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(400));
    }

    [Test]
    public async Task Delete_removes_an_unlinked_plain_user()
    {
        await Users().DeleteUserAsync(97003, CancellationToken.None);
        Assert.That(await CountAsync("""SELECT count(*) FROM "User" WHERE id = 97003"""), Is.Zero);
    }

    [Test]
    public async Task Identity_link_records_the_provider_subject_and_audit()
    {
        var subject = Guid.NewGuid().ToString();
        await Users().LinkIdentityAsync(
            PlainUserId,
            new IdentityLinkRequest(subject, "evidence-reference-1"),
            AdminId, CancellationToken.None);

        var linkedSubject = await ScalarAsync("""SELECT "providerSubject" FROM "User" WHERE id = 97003""");
        var audits = await CountAsync("""SELECT count(*) FROM "IdentityLinkAudit" WHERE "targetUserId" = 97003""");
        Assert.Multiple(() =>
        {
            Assert.That(linkedSubject, Is.EqualTo(subject));
            Assert.That(audits, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Identity_link_rejects_a_subject_already_linked_elsewhere()
    {
        var subject = Guid.NewGuid().ToString();
        await Users().LinkIdentityAsync(
            PlainUserId, new IdentityLinkRequest(subject, "evidence-reference-1"),
            AdminId, CancellationToken.None);

        var error = Assert.ThrowsAsync<DomainException>(() => Users().LinkIdentityAsync(
            ManagerId, new IdentityLinkRequest(subject, "evidence-reference-2"),
            AdminId, CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(409));
    }

    [Test]
    public async Task Identity_link_rejects_a_non_uuid_subject()
    {
        var error = Assert.ThrowsAsync<DomainException>(() => Users().LinkIdentityAsync(
            PlainUserId, new IdentityLinkRequest("not-a-uuid", "evidence-reference-1"),
            AdminId, CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(400));
    }

    private static JsonElement Json(string name) =>
        JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(name)).RootElement.Clone();
}
