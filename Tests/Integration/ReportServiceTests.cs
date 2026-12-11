using Tests.Support;
using Backend.Security;
using Backend.Services;

namespace Tests.Integration;

/// <summary>
/// Report read paths: department/status filters, invalid filters, date
/// validation and inclusive end dates, organization scoping, grouped
/// high-value totals, and the bounded XLSX export.
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed class ReportServiceTests : PostgresFixture
{
    private const long OrgId = 97701;
    private const long OtherOrgId = 97702;
    private const long DepartmentId = 97801;
    private const long OtherDepartmentId = 97802;
    private const long ApproverId = 97901;
    private const long OtherOrgApproverId = 97902;
    private const long CounterpartyId = 97950;
    private const int ExportCap = 5000;

    protected override string DatabaseName => "ghe_dotnet_reports";

    [OneTimeSetUp]
    public async Task SeedAsync()
    {
        await ExecuteAsync("""
            INSERT INTO "Organization" (id, name, "shortCode", "updatedAt")
            VALUES (97701, 'Report Org', 'RO', now()), (97702, 'Other Report Org', 'RO2', now());
            INSERT INTO "Department" (id, "organizationId", name, "updatedAt")
            VALUES (97801, 97701, 'Marketing', now()), (97802, 97701, 'Sales', now());
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position, "organizationId", "updatedAt")
            VALUES (97901, 'Report Approver', 'report.approver@verify.test', 'approver', 'RO-1', 'Head of HR', 97701, now()),
                   (97902, 'Other Report Approver', 'report.other@verify.test', 'approver', 'RO2-1', 'Head of HR', 97702, now());
            INSERT INTO "Counterparty" (id, name, "organizationId", "updatedAt")
            VALUES (97950, 'Report Supplier', 97701, now());
            INSERT INTO "SystemConfig" (id, "highValueThreshold", "mediumValueThreshold",
                "slaEscalationDays", "maxDeclarationsPerCounterparty", "maximumValue",
                "emailTemplate", "notificationTemplates")
            VALUES ('default', 1000, 1000, 3, 5, 1000000, 'template', '{}')
            ON CONFLICT (id) DO NOTHING;
            """);
    }

    [SetUp]
    public async Task ResetDeclarationsAsync()
    {
        await ExecuteAsync("""
            DELETE FROM "Declaration";
            INSERT INTO "Declaration"
                (id, type, value, status, priority, "organizationId", "eventDate", "submittedAt",
                 "declarerUserId", "counterpartyId", "updatedAt")
            VALUES
                ('GHE-2026-500001', 'Gift', 1500, 'Pending', 'High', 97701,
                 '2026-07-15T00:00:00Z', '2026-07-16T00:00:00Z', NULL, 97950, now()),
                ('GHE-2026-500002', 'Hospitality', 500, 'Approved', 'Low', 97701,
                 '2026-07-15T00:00:00Z', '2026-07-17T00:00:00Z', NULL, 97950, now()),
                ('GHE-2026-500003', 'Gift', 2500, 'Pending', 'High', 97701,
                 '2026-07-16T00:00:00Z', '2026-07-18T00:00:00Z', NULL, 97950, now()),
                ('GHE-2026-500004', 'Entertainment', 300, 'Pending', 'Low', 97702,
                 '2026-07-15T00:00:00Z', '2026-07-19T00:00:00Z', NULL, NULL, now());

            INSERT INTO "DeclarationSnapshot" ("declarationPk", "declarerName", "employeeNumber",
                                               "positionTitle", department, "managerDisplayName")
            SELECT d."declarationPk",
                   CASE d.id WHEN 'GHE-2026-500002' THEN 'Other Declarer' ELSE 'Report Declarer' END,
                   'RO-1', 'Analyst', CASE d.id WHEN 'GHE-2026-500002' THEN 'Sales' ELSE 'Marketing' END,
                   'Report Manager'
            FROM "Declaration" d;
            """);
    }

    private ReportService Reports() => new(DataSource);

    private static CurrentUser Approver() => new()
    {
        Id = ApproverId,
        Name = "Report Approver",
        Email = "report.approver@verify.test",
        Role = "approver",
        IsActive = true,
        OrganizationId = OrgId.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    private static CurrentUser OtherOrgApprover() => new()
    {
        Id = OtherOrgApproverId,
        Name = "Other Report Approver",
        Email = "report.other@verify.test",
        Role = "approver",
        IsActive = true,
        OrganizationId = OtherOrgId.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    [Test]
    public async Task List_filters_by_department_and_status()
    {
        var rows = await Reports().GetListAsync(
            Approver(), null, null, "Marketing", "Pending", null, 100, 0, CancellationToken.None);
        Assert.That(rows.Select(row => row.Id), Is.EquivalentTo(new[] { "GHE-2026-500001", "GHE-2026-500003" }));
    }

    [Test]
    public async Task List_treats_an_invalid_status_as_no_match()
    {
        var rows = await Reports().GetListAsync(
            Approver(), null, null, null, "NotAStatus", null, 100, 0, CancellationToken.None);
        Assert.That(rows, Is.Empty);
    }

    [Test]
    public async Task List_rejects_invalid_and_reversed_dates()
    {
        var invalid = Assert.ThrowsAsync<Backend.Database.DomainException>(() => Reports().GetListAsync(
            Approver(), "not-a-date", null, null, null, null, 100, 0, CancellationToken.None));
        var reversed = Assert.ThrowsAsync<Backend.Database.DomainException>(() => Reports().GetListAsync(
            Approver(), "2026-07-16", "2026-07-15", null, null, null, 100, 0, CancellationToken.None));
        Assert.Multiple(() =>
        {
            Assert.That(invalid!.Message, Is.EqualTo("Report dates must be valid ISO dates or timestamps."));
            Assert.That(reversed!.Message, Is.EqualTo("Report startDate must not be later than endDate."));
        });
    }

    [Test]
    public async Task Date_only_end_date_includes_the_whole_day()
    {
        var rows = await Reports().GetListAsync(
            Approver(), "2026-07-15", "2026-07-15", null, null, null, 100, 0, CancellationToken.None);
        Assert.That(rows.Select(row => row.Id),
            Is.EquivalentTo(new[] { "GHE-2026-500001", "GHE-2026-500002" }));
    }

    [Test]
    public async Task Organization_scope_limits_an_org_approver()
    {
        var own = await Reports().GetListAsync(
            Approver(), null, null, null, null, null, 100, 0, CancellationToken.None);
        var other = await Reports().GetListAsync(
            OtherOrgApprover(), null, null, null, null, null, 100, 0, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(own.Select(row => row.Id), Does.Not.Contain("GHE-2026-500004"));
            Assert.That(other.Select(row => row.Id), Is.EquivalentTo(new[] { "GHE-2026-500004" }));
        });
    }

    [Test]
    public async Task High_value_groups_by_employee_with_totals()
    {
        var rows = await Reports().GetHighValueAsync(
            Approver(), null, null, null, null, CancellationToken.None);
        var declarer = rows.Single(row => row.Employee == "Report Declarer");
        Assert.Multiple(() =>
        {
            // 1500 (Gift) + 2500 (Gift) are at/above the 1000 threshold.
            Assert.That(declarer.DeclarationCount, Is.EqualTo(2));
            Assert.That(declarer.TotalValue, Is.EqualTo(4000m));
            Assert.That(declarer.AverageValue, Is.EqualTo(2000m));
            Assert.That(declarer.TotalGift, Is.EqualTo(4000m));
        });
    }

    [Test]
    public async Task Export_returns_an_xlsx_document()
    {
        var export = await Reports().ExportAsync(
            Approver(), null, null, null, null, null, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(export.Content.Length, Is.GreaterThan(2));
            // XLSX is a ZIP container.
            Assert.That(export.Content[0], Is.EqualTo((byte)'P'));
            Assert.That(export.Content[1], Is.EqualTo((byte)'K'));
        });
    }

    [Test]
    public async Task Export_beyond_the_row_cap_is_rejected()
    {
        // Same organization as the caller: the export is org-scoped.
        await ExecuteAsync($"""
            INSERT INTO "Declaration" (id, type, value, status, priority, "organizationId", "updatedAt")
            SELECT 'GHE-2026-6' || lpad(n::text, 5, '0'), 'Gift', 10, 'Pending', 'Low', {OrgId}, now()
            FROM generate_series(1, {ExportCap}) AS n;
            """);
        var error = Assert.ThrowsAsync<Backend.Database.DomainException>(() => Reports().ExportAsync(
            Approver(), null, null, null, null, null, CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(413));
    }
}
