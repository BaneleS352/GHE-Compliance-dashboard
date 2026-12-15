using Backend.Contracts;
using Backend.Database;
using Backend.Security;
using Backend.Services;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Tests.Support;

namespace Tests.Integration;

/// <summary>
/// Declaration lifecycle contracts against a disposable PostgreSQL database:
/// creation validation and derivation, approval authorization/decision
/// mapping/self-approval/step order, admin status override guards, deletion
/// guards, and audit rows. Requires TEST_DATABASE_URL.
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed class DeclarationLifecycleTests : PostgresFixture
{
    protected override string DatabaseName => "ghe_dotnet_lifecycle";

    private const long OrgId = 95001;
    private const long OtherOrgId = 95002;
    private const long MarketingId = 95101;
    private const long HrDepartmentId = 95102;
    private const long DeclarerId = 95201;
    private const long ManagerId = 95202;
    private const long HrId = 95203;
    private const long AdminId = 95204;
    private const long PeerId = 95205;
    private const long OtherOrgApproverId = 95206;
    private const long NoManagerId = 95207;
    private const long ConfiguredHrId = 95208;
    private const string ConfiguredHrCode = "LC-HR-AUTO";

    [OneTimeSetUp]
    public async Task SeedAsync()
    {
        await using var connection = await DataSource.OpenConnectionAsync();
        await using var seed = new NpgsqlCommand("""
            INSERT INTO "Organization" (id, name, "shortCode", "updatedAt")
            VALUES (95001, 'Lifecycle Org', 'LC', now()), (95002, 'Other Lifecycle Org', 'LO2', now());
            INSERT INTO "Department" (id, "organizationId", name, "updatedAt")
            VALUES (95101, 95001, 'Marketing', now()), (95102, 95001, 'HR', now());
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position,
                                "organizationId", "departmentId", "managerId", "isActive", "updatedAt")
            VALUES
                (95201, 'Lifecycle Declarer', 'lifecycle.declarer@verify.test', 'teamMember', 'LC-1', 'Analyst', 95001, 95101, 95202, true, now()),
                (95202, 'Lifecycle Manager', 'lifecycle.manager@verify.test', 'approver', 'LC-2', 'Line Manager', 95001, 95101, 95203, true, now()),
                (95203, 'Lifecycle HR', 'lifecycle.hr@verify.test', 'approver', 'LC-3', 'Head of HR', 95001, 95102, NULL, true, now()),
                (95204, 'Lifecycle Admin', 'lifecycle.admin@verify.test', 'admin', 'LC-4', 'Administrator', 95001, 95101, NULL, true, now()),
                (95205, 'Lifecycle Peer', 'lifecycle.peer@verify.test', 'teamMember', 'LC-5', 'Analyst', 95001, 95101, 95202, true, now()),
                (95206, 'Other Org Approver', 'lifecycle.other@verify.test', 'approver', 'LO2-1', 'Line Manager', 95002, NULL, NULL, true, now()),
                (95207, 'Lifecycle No Manager', 'lifecycle.nomanager@verify.test', 'teamMember', 'LC-7', 'Analyst', 95001, 95101, NULL, true, now()),
                (95208, 'Configured HR Approver', 'lifecycle.configured.hr@verify.test', 'teamMember', 'LC-HR-AUTO', 'Head of HR', 95002, NULL, NULL, true, now()),
                (95209, 'Duplicate HR Account', 'lifecycle.duplicate.hr@verify.test', 'teamMember', 'LC-HR-AUTO', 'Head of HR', 95001, 95102, NULL, false, now());

            INSERT INTO "SystemConfig" (id, "highValueThreshold", "mediumValueThreshold",
                "slaEscalationDays", "maxDeclarationsPerCounterparty", "maximumValue",
                "emailTemplate", "notificationTemplates")
            VALUES ('default', 1000, 1000, 3, 5, 1000000, 'Lifecycle template', '{}')
            ON CONFLICT (id) DO NOTHING;

            INSERT INTO "ApprovalOption" (id, value, label)
            VALUES ('opt-accept', 'accept', 'Approved'),
                   ('opt-return', 'return', 'Returned'),
                   ('opt-decline', 'decline', 'Declined'),
                   ('opt-org', 'org', 'Approved for pool'),
                   ('opt-foundation', 'foundation', 'Approved for foundation')
            ON CONFLICT (id) DO NOTHING;

            INSERT INTO "WorkflowRule" (id, name, condition, priority, "updatedAt")
            VALUES (1, 'Low value', 'low', 1, now()), (2, 'High value', 'high', 2, now())
            ON CONFLICT (id) DO NOTHING;
            INSERT INTO "WorkflowRuleStep" ("ruleId", "order", role, label)
            VALUES (1, 1, 'lineManager', 'Line Manager Review'),
                   (2, 1, 'lineManager', 'Line Manager Review'),
                   (2, 2, 'hr', 'HR Review')
            ON CONFLICT ("ruleId", "order") DO NOTHING;
            """, connection);
        await seed.ExecuteNonQueryAsync();
    }

    [SetUp]
    public async Task ResetDeclarationsAsync()
    {
        await using var connection = await DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            DELETE FROM "Declaration";
            DELETE FROM "EmailOutbox";
            DELETE FROM "AttachmentCleanupOutbox";
            DELETE FROM "UploadedFile";
            UPDATE "User" SET name = 'Lifecycle Manager', email = 'lifecycle.manager@verify.test',
                "teamMemberNumber" = 'LC-2', position = 'Line Manager' WHERE id = 95202;
            UPDATE "User" SET "isActive" = false WHERE id = 95209;
            UPDATE "SystemConfig" SET "notificationTemplates" = '{}' WHERE id = 'default';
            """, connection);
        await command.ExecuteNonQueryAsync();
    }

    // ---------- Creation ----------

    [Test]
    public async Task Create_rejects_another_user_for_a_team_member()
    {
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Declarations().CreateAsync(Declarer(), Request(employeeId: PeerId), CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("cannot_create_other_user"));
    }

    [Test]
    public async Task Create_rejects_another_organization_for_a_non_admin()
    {
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Declarations().CreateAsync(Declarer(), Request(organizationId: OtherOrgId), CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("cannot_create_other_organization"));
    }

    [Test]
    public async Task Create_uses_his_profile_values_instead_of_client_team_member_details()
    {
        var request = Request() with
        {
            Employee = "Forged Name",
            TeamMemberNumber = "FORGED-CODE",
            LineManager = "Forged Manager",
            Position = "Forged Position",
            Department = "Forged Department",
            Company = "Forged Company",
        };

        var created = await Declarations().CreateAsync(Declarer(), request, CancellationToken.None);
        await using var connection = await DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """SELECT "declarerName", "employeeNumber", "positionTitle", department, "managerDisplayName" FROM "DeclarationSnapshot" WHERE "declarationPk" = (SELECT "declarationPk" FROM "Declaration" WHERE id = $1)""",
            connection);
        command.Parameters.AddWithValue(created.Id);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.That(await reader.ReadAsync(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(reader.GetString(0), Is.EqualTo("Lifecycle Declarer"));
            Assert.That(reader.GetString(1), Is.EqualTo("LC-1"));
            Assert.That(reader.GetString(2), Is.EqualTo("Analyst"));
            Assert.That(reader.GetString(3), Is.EqualTo("Marketing"));
            Assert.That(reader.GetString(4), Is.EqualTo("Lifecycle Manager"));
        });
    }

    [Test]
    public async Task Create_rejects_an_unknown_organization_for_an_admin()
    {
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Declarations().CreateAsync(Admin(), Request(organizationId: 99999), CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("invalid_organization"));
    }

    [Test]
    public async Task Create_rejects_values_above_the_configured_maximum()
    {
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Declarations().CreateAsync(Declarer(), Request(value: 1_000_001), CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("maximum_value_exceeded"));
    }

    [Test]
    public async Task Create_rejects_money_with_more_than_two_decimals()
    {
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Declarations().CreateAsync(Declarer(), Request(value: 10.123m), CancellationToken.None));
        Assert.That(error!.Message, Does.Contain("no more than two decimal places"));
    }

    [Test]
    public async Task Create_rejects_an_invalid_type()
    {
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Declarations().CreateAsync(Declarer(), Request(type: "Bribe"), CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("invalid_request"));
    }

    [Test]
    public async Task Create_rejects_a_self_service_profile_without_a_manager()
    {
        var caller = User(NoManagerId, "teamMember");
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Declarations().CreateAsync(caller, Request(employeeId: NoManagerId), CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("incomplete_profile"));
    }

    [Test]
    public async Task Create_derives_priority_and_draft_status()
    {
        var created = await Declarations().CreateAsync(
            Declarer(), Request(value: 1500), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(created.Status, Is.EqualTo("Draft"));
            Assert.That(created.Priority, Is.EqualTo("High"));
            Assert.That(created.Id, Does.StartWith("GHE-"));
        });
    }

    [Test]
    public async Task Salary_manager_receives_the_pending_approval_email()
    {
        await ExecuteAsync("""
            UPDATE "User" SET name = 'Michael Collins', email = 'michael@verify.test',
                "teamMemberNumber" = '2951', position = 'Salary Manager'
            WHERE id = 95202;
            UPDATE "SystemConfig" SET "notificationTemplates" =
                '{"managerApproval":{"subject":"Approval [Declaration ID]","body":"Hello [Approving Manager Name]"}}'
            WHERE id = 'default';
            """);

        var dataSource = DataSource;
        var notifications = new NotificationService(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EMAIL_DELIVERY_ENABLED"] = "true",
            })
            .Build());
        var declarations = new DeclarationService(dataSource, new WorkflowService(dataSource), notifications);
        var draft = await declarations.CreateAsync(Declarer(), Request(), CancellationToken.None);
        await declarations.SubmitAsync(Declarer(), draft.Id, CancellationToken.None);

        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT d."currentApproverUserId", o.event, o."recipientEmail"
            FROM "Declaration" d
            JOIN "EmailOutbox" o ON o."declarationId" = d.id
            WHERE d.id = $1
            """, connection);
        command.Parameters.AddWithValue(draft.Id);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.That(await reader.ReadAsync(), Is.True, "submission queues the approval email");
        Assert.Multiple(() =>
        {
            Assert.That(reader.GetInt64(0), Is.EqualTo(ManagerId));
            Assert.That(reader.GetString(1), Is.EqualTo("managerApproval"));
            Assert.That(reader.GetString(2), Is.EqualTo("michael@verify.test"));
        });
    }

    // ---------- Approval ----------

    [Test]
    public async Task Approve_rejects_a_non_approver()
    {
        var id = await CreateAndSubmitAsync(value: 100);
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Workflows().ApproveAsync(Declarer(), new WorkflowService.ApproveRequest(id, "accept", null), CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("not_approver"));
    }

    [Test]
    public async Task Approve_rejects_a_user_from_another_organization()
    {
        var id = await CreateAndSubmitAsync(value: 100);
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Workflows().ApproveAsync(User(OtherOrgApproverId, "approver"), new WorkflowService.ApproveRequest(id, "accept", null), CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("cannot_approve_other_organization"));
    }

    [Test]
    public async Task Approve_rejects_a_non_assignee()
    {
        var id = await CreateAndSubmitAsync(value: 100);
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Workflows().ApproveAsync(User(HrId, "approver", "HR"), new WorkflowService.ApproveRequest(id, "accept", null), CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("not_assignee"));
    }

    [Test]
    public async Task Approve_rejects_an_invalid_decision()
    {
        var id = await CreateAndSubmitAsync(value: 100);
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Workflows().ApproveAsync(Manager(), new WorkflowService.ApproveRequest(id, "bribe", null), CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("invalid_decision"));
    }

    [Test]
    public async Task Approve_rejects_self_approval()
    {
        // Simulates a misconfigured step assigned to the declarer.
        var id = await CreateAndSubmitAsync(value: 100, caller: Manager());
        await ExecuteAsync("""
            UPDATE "WorkflowInstanceStep" SET "assigneeId" = 95202
            WHERE "declarationPk" = (SELECT "declarationPk" FROM "Declaration" WHERE id = $1) AND "stepOrder" = 1
            """, id);
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Workflows().ApproveAsync(Manager(), new WorkflowService.ApproveRequest(id, "accept", null), CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("self_approval"));
    }

    [Test]
    public async Task Approval_decisions_drive_declaration_status()
    {
        // High value: the line manager is followed by HR.
        var accepted = await CreateAndSubmitAsync(value: 1500);
        var afterManager = await Workflows().ApproveAsync(
            Manager(), new WorkflowService.ApproveRequest(accepted, "accept", "ok"), CancellationToken.None);
        Assert.That(afterManager.NewStatus, Is.EqualTo("Pending"));
        var afterHr = await Workflows().ApproveAsync(
            User(HrId, "approver", "HR"), new WorkflowService.ApproveRequest(accepted, "accept", "ok"), CancellationToken.None);
        Assert.That(afterHr.NewStatus, Is.EqualTo("Approved"));

        var returned = await CreateAndSubmitAsync(value: 100);
        var afterReturn = await Workflows().ApproveAsync(
            Manager(), new WorkflowService.ApproveRequest(returned, "return", "more detail"), CancellationToken.None);
        Assert.That(afterReturn.NewStatus, Is.EqualTo("Returned"));

        var declined = await CreateAndSubmitAsync(value: 100);
        var afterDecline = await Workflows().ApproveAsync(
            Manager(), new WorkflowService.ApproveRequest(declined, "decline", "no"), CancellationToken.None);
        Assert.That(afterDecline.NewStatus, Is.EqualTo("Declined"));
    }

    [Test]
    public async Task Configured_HR_team_member_is_assigned_and_can_approve_cross_organization()
    {
        var declaration = await CreateAsync(value: 1500);
        var declarations = Declarations(ConfiguredHrCode);
        await declarations.SubmitAsync(Declarer(), declaration, CancellationToken.None);

        var managerDecision = await Workflows().ApproveAsync(
            Manager(), new WorkflowService.ApproveRequest(declaration, "accept", null), CancellationToken.None);
        Assert.That(managerDecision.NewStatus, Is.EqualTo("Pending"));

        var configuredWorkflows = Workflows(ConfiguredHrCode);
        var (items, total) = await configuredWorkflows.FetchActionableQueueAsync(
            ConfiguredHr(), 100, 0, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(total, Is.EqualTo(1));
            Assert.That(items.Select(item => item.Declaration.Id), Does.Contain(declaration));
        });

        var decision = await configuredWorkflows.ApproveAsync(
            ConfiguredHr(), new WorkflowService.ApproveRequest(declaration, "accept", null), CancellationToken.None);
        Assert.That(decision.NewStatus, Is.EqualTo("Approved"));
        Assert.That(await ScalarAsync("SELECT role FROM \"User\" WHERE id = 95208"), Is.EqualTo("teamMember"));
    }

    [Test]
    public async Task Configured_HR_missing_account_fails_submission_closed()
    {
        var declaration = await CreateAsync(value: 1500);
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Declarations("NO-SUCH-HR-CODE").SubmitAsync(Declarer(), declaration, CancellationToken.None));

        Assert.That(error!.ErrorCode, Is.EqualTo("hr_approver_unavailable"));
    }

    [Test]
    public async Task Configured_HR_duplicate_active_accounts_fail_submission_closed()
    {
        await ExecuteAsync("UPDATE \"User\" SET \"isActive\" = true WHERE id = 95209");
        var declaration = await CreateAsync(value: 1500);
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Declarations(ConfiguredHrCode).SubmitAsync(Declarer(), declaration, CancellationToken.None));

        Assert.That(error!.ErrorCode, Is.EqualTo("hr_approver_ambiguous"));
    }

    // ---------- Admin status override ----------

    [Test]
    public async Task Override_rejects_a_non_admin()
    {
        var id = await CreateAsync();
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Declarations().OverrideStatusAsync(Declarer(), id, "Returned", CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("admin_only"));
    }

    [Test]
    public async Task Override_rejects_an_invalid_status()
    {
        var id = await CreateAsync();
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Declarations().OverrideStatusAsync(Admin(), id, "Lost", CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("invalid_status"));
    }

    [Test]
    public async Task Override_rejects_resetting_a_submitted_declaration_to_draft()
    {
        var id = await CreateAndSubmitAsync(value: 100);
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Declarations().OverrideStatusAsync(Admin(), id, "Draft", CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("draft_with_workflow"));
    }

    [Test]
    public async Task Override_rejects_pending_without_an_actionable_step()
    {
        var id = await CreateAsync();
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Declarations().OverrideStatusAsync(Admin(), id, "Pending", CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("pending_without_step"));
    }

    [Test]
    public async Task Override_rejects_returned_or_terminal_with_a_pending_step()
    {
        var id = await CreateAndSubmitAsync(value: 1500);
        await Workflows().ApproveAsync(Manager(), new WorkflowService.ApproveRequest(id, "accept", null), CancellationToken.None);

        var returned = Assert.ThrowsAsync<DomainException>(() =>
            Declarations().OverrideStatusAsync(Admin(), id, "Returned", CancellationToken.None));
        var approved = Assert.ThrowsAsync<DomainException>(() =>
            Declarations().OverrideStatusAsync(Admin(), id, "Approved", CancellationToken.None));
        Assert.Multiple(() =>
        {
            Assert.That(returned!.ErrorCode, Is.EqualTo("returned_with_pending_step"));
            Assert.That(approved!.ErrorCode, Is.EqualTo("terminal_with_pending_step"));
        });
    }

    [Test]
    public async Task Override_records_an_audit_row()
    {
        var id = await CreateAsync();
        await Declarations().OverrideStatusAsync(Admin(), id, "Returned", CancellationToken.None);
        var actions = await AuditActionsAsync(id);
        Assert.That(actions, Does.Contain("status_overridden"));
    }

    // ---------- Audit and deletion ----------

    [Test]
    public async Task Lifecycle_writes_audit_rows()
    {
        var id = await CreateAndSubmitAsync(value: 100);
        await Workflows().ApproveAsync(Manager(), new WorkflowService.ApproveRequest(id, "accept", null), CancellationToken.None);
        var actions = await AuditActionsAsync(id);
        Assert.That(actions, Is.EqualTo(new[] { "created", "submitted", "workflow_decision" }));
    }

    [Test]
    public async Task Delete_rejects_a_submitted_declaration()
    {
        var id = await CreateAndSubmitAsync(value: 100);
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Declarations().DeleteAsync(Declarer(), id, CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("not_draft"));
    }

    [Test]
    public async Task Delete_rejects_another_users_draft()
    {
        var id = await CreateAsync();
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Declarations().DeleteAsync(User(PeerId, "teamMember"), id, CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("cannot_delete_other_user"));
    }

    // ---------- Helpers ----------

    private DeclarationService Declarations(string? hrApproverEmployeeCode = null)
    {
        var dataSource = DataSource;
        var configuration = TestConfiguration(hrApproverEmployeeCode);
        return new DeclarationService(
            dataSource, new WorkflowService(dataSource, configuration),
            new NotificationService(new EnvConfiguration()));
    }

    private WorkflowService Workflows(string? hrApproverEmployeeCode = null) =>
        new(DataSource, TestConfiguration(hrApproverEmployeeCode));

    private static IConfiguration TestConfiguration(string? hrApproverEmployeeCode) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [Backend.Configuration.AppSettings.HrApproverEmployeeCode] = hrApproverEmployeeCode,
        }).Build();

    private static CurrentUser User(long id, string role, string? department = "Marketing", string? position = null) => new()
    {
        Id = id,
        Name = $"User {id}",
        Email = $"user{id}@verify.test",
        Role = role,
        IsActive = true,
        IsAdmin = role == "admin",
        OrganizationId = (id == OtherOrgApproverId || id == ConfiguredHrId ? OtherOrgId : OrgId)
            .ToString(System.Globalization.CultureInfo.InvariantCulture),
        Department = department,
        Position = position,
    };

    private static CurrentUser Declarer() => User(DeclarerId, "teamMember");
    private static CurrentUser Manager() => User(ManagerId, "approver", position: "Line Manager");
    private static CurrentUser ConfiguredHr() => User(ConfiguredHrId, "teamMember", "HR", "Head of HR") with
    {
        IsApprover = true,
        TeamMemberNumber = ConfiguredHrCode,
    };
    private static CurrentUser Admin() => User(AdminId, "admin");

    private static CreateDeclarationRequest Request(
        decimal value = 100, string type = "Gift", long? employeeId = null,
        long? organizationId = null, string counterparty = "Lifecycle Supplier") => new(
        Employee: "Lifecycle Declarer",
        EmployeeId: (employeeId ?? DeclarerId).ToString(System.Globalization.CultureInfo.InvariantCulture),
        TeamMemberNumber: "LC-1",
        LineManager: "Lifecycle Manager",
        Position: "Analyst",
        Department: "Marketing",
        Company: "Lifecycle Org",
        Team: null,
        Type: type,
        Counterparty: counterparty,
        Value: value,
        Submitted: "2026-12-01",
        Approver: "Lifecycle Manager",
        ApproverId: ManagerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Priority: "Low",
        Description: "Lifecycle fixture declaration",
        Relationship: "Supplier",
        ReceivedGiven: "Received",
        From: "Supplier",
        ContactPerson: "Contact",
        BiddingProcess: "No",
        ContractNegotiation: null,
        Occasion: "Festive",
        Date: "2026-11-30",
        Instances: "1",
        PublicOfficial: "No",
        Substantiation: value >= 1000 ? "Substantiation for high value" : null,
        OrganizationId: (organizationId ?? OrgId).ToString(System.Globalization.CultureInfo.InvariantCulture));

    private async Task<string> CreateAsync(CurrentUser? caller = null, decimal value = 100)
    {
        var created = await Declarations().CreateAsync(
            caller ?? Declarer(), Request(value: value, employeeId: caller?.Id), CancellationToken.None);
        return created.Id;
    }

    private async Task<string> CreateAndSubmitAsync(decimal value = 100, CurrentUser? caller = null)
    {
        var who = caller ?? Declarer();
        var id = await CreateAsync(who, value);
        await Declarations().SubmitAsync(who, id, CancellationToken.None);
        return id;
    }

    private async Task<List<string>> AuditActionsAsync(string declarationId)
    {
        var actions = new List<string>();
        await using var connection = await DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT action FROM "DeclarationAuditEvent"
            WHERE "declarationId" = $1 ORDER BY id ASC
            """, connection);
        command.Parameters.AddWithValue(declarationId);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            actions.Add(reader.GetString(0));
        }

        return actions;
    }

}
