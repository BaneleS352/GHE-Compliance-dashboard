using Backend.Contracts;
using Backend.Security;
using Backend.Services;
using Npgsql;
using Tests.Support;

namespace Tests.Integration;

/// <summary>
/// Calendar-date regression: <c>Declaration.eventDate</c> is a DATE column, so
/// storing and filtering must not depend on the PostgreSQL session time zone.
/// The disposable database is configured with a negative-offset zone, where
/// binding a UTC timestamp would shift the stored date by a day.
/// Requires TEST_DATABASE_URL.
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed class TimezoneRegressionTests : PostgresFixture
{
    protected override string DatabaseName => "ghe_dotnet_timezone";

    private const long OrgId = 93001;
    private const long DepartmentId = 93101;
    private const long DeclarerId = 93201;
    private const long ManagerId = 93202;
    private const string EventDate = "2026-11-30";

    protected override async Task ConfigureDatabaseAsync(
        NpgsqlConnection adminConnection, string databaseName)
    {
        // New sessions in this database run in a negative-offset zone.
        await using var timezone = new NpgsqlCommand(
            $"ALTER DATABASE \"{databaseName}\" SET timezone TO 'America/New_York'", adminConnection);
        await timezone.ExecuteNonQueryAsync();
    }

    [OneTimeSetUp]
    public async Task SeedAsync()
    {
        await using var connection = await DataSource.OpenConnectionAsync();
        await using var seed = new NpgsqlCommand("""
            INSERT INTO "Organization" (id, name, "shortCode", "updatedAt")
            VALUES (93001, 'Timezone Org', 'TZ', now());
            INSERT INTO "Department" (id, "organizationId", name, "updatedAt")
            VALUES (93101, 93001, 'Marketing', now());
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position,
                                "organizationId", "departmentId", "managerId", "updatedAt")
            VALUES (93201, 'Timezone User', 'timezone.user@verify.test', 'teamMember', 'TZ-1',
                    'Analyst', 93001, 93101, 93202, now()),
                   (93202, 'Timezone Manager', 'timezone.manager@verify.test', 'approver', 'TZ-2',
                    'Line Manager', 93001, 93101, NULL, now());
            INSERT INTO "SystemConfig" (id, "highValueThreshold", "mediumValueThreshold",
                "slaEscalationDays", "maxDeclarationsPerCounterparty", "maximumValue",
                "emailTemplate", "notificationTemplates")
            VALUES ('default', 1000, 1000, 3, 5, 1000000, 'Timezone template', '{}');
            """, connection);
        await seed.ExecuteNonQueryAsync();
    }

    [Test]
    public async Task Declaration_date_is_stored_and_filtered_as_a_calendar_date()
    {
        var declarations = new DeclarationService(
            DataSource, new WorkflowService(DataSource), new NotificationService(new EnvConfiguration()));
        var created = await declarations.CreateAsync(User(DeclarerId), Request(EventDate), CancellationToken.None);

        Assert.That(await StoredEventDateAsync(created.Id), Is.EqualTo(EventDate),
            "a DATE column must keep the requested calendar date in any session time zone");

        var reports = new ReportService(DataSource);
        var approver = User(ManagerId, "approver");
        var sameDay = await reports.GetListAsync(
            approver, EventDate, EventDate, null, null, null, 100, 0, CancellationToken.None);
        var nextDay = await reports.GetListAsync(
            approver, "2026-12-01", "2026-12-01", null, null, null, 100, 0, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(sameDay.Select(row => row.Id), Does.Contain(created.Id));
            Assert.That(nextDay.Select(row => row.Id), Does.Not.Contain(created.Id));
        });
    }

    private async Task<string> StoredEventDateAsync(string declarationId)
    {
        await using var connection = await DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """SELECT to_char("eventDate", 'YYYY-MM-DD') FROM "Declaration" WHERE id = $1""", connection);
        command.Parameters.AddWithValue(declarationId);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static CurrentUser User(long id, string role = "teamMember") => new()
    {
        Id = id,
        Name = $"User {id}",
        Email = $"user{id}@verify.test",
        Role = role,
        IsActive = true,
        IsAdmin = role == "admin",
        OrganizationId = OrgId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Department = "Marketing",
        Position = role == "approver" ? "Line Manager" : "Analyst",
    };

    private static CreateDeclarationRequest Request(string date) => new(
        Employee: "Timezone User",
        EmployeeId: DeclarerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        TeamMemberNumber: "TZ-1",
        LineManager: "Timezone Manager",
        Position: "Analyst",
        Department: "Marketing",
        Company: "Timezone Org",
        Team: null,
        Type: "Gift",
        Counterparty: "Timezone Supplier",
        Value: 100,
        Submitted: "2026-12-01",
        Approver: "Timezone Manager",
        ApproverId: ManagerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Priority: "Low",
        Description: "Timezone fixture declaration",
        Relationship: "Supplier",
        ReceivedGiven: "Received",
        From: "Supplier",
        ContactPerson: "Contact",
        BiddingProcess: "No",
        ContractNegotiation: null,
        Occasion: "Festive",
        Date: date,
        Instances: "1",
        PublicOfficial: "No",
        Substantiation: null,
        OrganizationId: OrgId.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
