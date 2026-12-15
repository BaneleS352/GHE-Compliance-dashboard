using Backend.Security;
using Backend.Services;

namespace Tests.Unit;

/// <summary>
/// Port of the `organization.test.ts` scope predicates (plan §6.1):
/// `isOutsideOrganizationScope` denies a mismatch only when both caller and
/// record have non-null organization IDs and the caller is not an admin.
/// </summary>
[Category("Unit")]
public sealed class DeclarationAccessPolicyTests
{
    private static CurrentUser User(string role, long? organizationId, string? department = null, string? position = null) =>
        new()
        {
            Id = 42,
            Role = role,
            OrganizationId = organizationId?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Department = department,
            Position = position,
            IsActive = true,
        };

    [TestCase("admin", 1, 2, false)]
    [TestCase("teamMember", 1, 2, true)]
    [TestCase("approver", 1, 2, true)]
    [TestCase("teamMember", 1, 1, false)]
    // Node semantics: a null (global) caller organization is NOT outside
    // scope here — global-user access is governed by route-specific rules.
    [TestCase("teamMember", null, 2, false)]
    [TestCase("teamMember", 1, null, false)]
    public void IsOutsideOrganizationScope_matches_node_semantics(string role, long? callerOrg, long? recordOrg, bool expected)
    {
        var caller = User(role, callerOrg);
        Assert.That(DeclarationAccessPolicy.IsOutsideOrganizationScope(caller, recordOrg), Is.EqualTo(expected));
    }

    [Test]
    public void Admin_is_never_outside_organization_scope()
    {
        var admin = User("admin", organizationId: null);
        Assert.That(DeclarationAccessPolicy.IsOutsideOrganizationScope(admin, 77), Is.False);    }

    [TestCase("approver", "Line Manager", "Marketing", "Finance", true)]
    [TestCase("approver", "Line Manager", "Marketing", "Marketing", false)]
    [TestCase("approver", "Compliance Officer", "Marketing", "Finance", false)]
    [TestCase("teamMember", "Line Manager", "Marketing", "Finance", false)]
    [TestCase("approver", "Line Manager", null, "Finance", false)]
    [TestCase("approver", "Line Manager", "Marketing", null, true)]
    public void IsCrossDepartmentLineManager_applies_to_line_managers_only(
        string role, string? position, string? callerDepartment, string? snapshotDepartment, bool expected)
    {
        var caller = User(role, organizationId: 1, department: callerDepartment, position: position);
        Assert.That(
            DeclarationAccessPolicy.IsCrossDepartmentLineManager(caller, snapshotDepartment),
            Is.EqualTo(expected));
    }

    [Test]
    public void Role_gates_match_stored_role_values()
    {
        // Stored roles are lowercase values (Node roleMap); UI labels are
        // never persisted.
        Assert.That(UserAccessPolicy.IsAdmin(User("admin", null)), Is.True);
        Assert.That(UserAccessPolicy.IsAdmin(User("Administrator", null)), Is.False);
        Assert.That(UserAccessPolicy.IsApprover(User("approver", null)), Is.True);
        Assert.That(UserAccessPolicy.IsTeamMember(User("teamMember", null)), Is.True);
    }

    [Test]
    public void Effective_approver_keeps_team_member_capabilities()
    {
        var user = User("teamMember", 1) with { IsApprover = true };

        Assert.Multiple(() =>
        {
            Assert.That(UserAccessPolicy.IsApprover(user), Is.True);
            Assert.That(UserAccessPolicy.IsTeamMember(user), Is.True);
        });
    }
}
