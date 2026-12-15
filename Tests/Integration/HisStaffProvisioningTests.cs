using System.Net;
using System.Text;
using Backend.Services;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Tests.Integration;

/// <summary>
/// HIS-backed local employee provisioning: verified records create or update a
/// local account (department, manager, HIS-owned fields), while identity
/// mismatches, unmapped companies, email ownership conflicts, and disabled
/// accounts fail closed with typed reasons. HIS is a fake HTTPS handler.
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed class HisStaffProvisioningTests : Tests.Support.PostgresFixture
{
    private const long OrgId = 98001;
    private const long DepartmentId = 98101;

    protected override string DatabaseName => "ghe_dotnet_his_provisioning";

    [OneTimeSetUp]
    public async Task SeedAsync()
    {
        await ExecuteAsync("""
            INSERT INTO "Organization" (id, name, "shortCode", "updatedAt")
            VALUES (98001, 'Hollywoodbets Group', 'HB', now());
            INSERT INTO "Department" (id, "organizationId", name, "updatedAt")
            VALUES (98101, 98001, 'Marketing', now());
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position,
                                "organizationId", "departmentId", "isActive", "updatedAt")
            VALUES (98201, 'HIS Manager', 'his.manager@verify.test', 'approver', 'HB-10001',
                    'Line Manager', 98001, 98101, true, now()),
                   (98202, 'Old Salary Manager', 'old.salary.manager@verify.test', 'approver', '__HS0286',
                    'Finance Manager', 98001, 98101, true, now());
            """);
    }

    [TearDown]
    public async Task ResetProvisionedUsersAsync()
    {
        await ExecuteAsync("""
            DELETE FROM "User" WHERE id NOT IN (98201, 98202);
            UPDATE "User" SET "isActive" = true WHERE id = 98201;
            UPDATE "User" SET "isActive" = true WHERE id = 98202;
            """);
    }

    private HisStaffProvisioningService Provisioning(HttpResponseMessage? hisResponse = null) =>
        new(DataSource, new FakeHttpClientFactory(hisResponse ?? StaffResponse()), Configuration());

    private static IConfiguration Configuration() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LOCAL_AUTH_ENABLED"] = "true",
            ["HIS_BASE_URL"] = "https://his.test/staff",
            ["HIS_ALLOWED_HOSTS"] = "his.test",
            ["HIS_TOKEN"] = "test-his-token",
        }).Build();

    [Test]
    public async Task Verified_record_creates_a_local_account_with_department_and_manager()
    {
        var provisioned = await Provisioning(StaffResponse(SalaryManagerEmployeeCode: "__HS0286", SalaryManagerEntityCode: "2951"))
            .ProvisionAsync("HB-204478", CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(provisioned.Name, Is.EqualTo("Nomvula Dlamini"));
            Assert.That(provisioned.Email, Is.EqualTo("nomvula@hb.co.za"));
            Assert.That(provisioned.Role, Is.EqualTo("teamMember"));
            Assert.That(provisioned.LocalAuthEnabled, Is.True);
            Assert.That(provisioned.IsActive, Is.True);
        });
        await using var connection = await DataSource.OpenConnectionAsync();
        await using var row = new NpgsqlCommand(
            """
            SELECT "organizationId", "departmentId", "managerId", "staffBranchCode"
            FROM "User" WHERE id = $1
            """, connection);
        row.Parameters.AddWithValue(provisioned.Id);
        await using var reader = await row.ExecuteReaderAsync();
        await reader.ReadAsync();
        Assert.Multiple(() =>
        {
            Assert.That(reader.GetInt64(0), Is.EqualTo(OrgId));
            Assert.That(reader.GetInt64(1), Is.EqualTo(DepartmentId));
            Assert.That(reader.GetInt64(2), Is.EqualTo(98202L), "the SalaryManager is linked");
            Assert.That(reader.GetString(3), Is.EqualTo("HOLLYWOODBETS"));
        });
        Assert.That(await CountAsync("""SELECT count(*) FROM "User" WHERE id = 98202 AND name = 'Michael Collins' AND email = 'michael@hb.co.za'"""),
            Is.EqualTo(1), "the existing SalaryManager profile is refreshed from HIS");
    }

    [Test]
    public async Task Provisioning_is_idempotent_for_the_same_employee()
    {
        var first = await Provisioning().ProvisionAsync("HB-204478", CancellationToken.None);
        var second = await Provisioning().ProvisionAsync("HB-204478", CancellationToken.None);
        Assert.That(second.Id, Is.EqualTo(first.Id));
        Assert.That(await CountAsync("""SELECT count(*) FROM "User" WHERE "teamMemberNumber" = 'HB-204478'"""),
            Is.EqualTo(1));
    }

    [Test]
    public async Task Existing_employee_is_reconciled_to_his_company()
    {
        await ExecuteAsync("""
            INSERT INTO "Organization" (id, name, "shortCode", "updatedAt")
            VALUES (98002, 'Previous Org', 'OS', now());
            INSERT INTO "Department" (id, "organizationId", name, "updatedAt")
            VALUES (98102, 98002, 'Marketing', now());
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position,
                                 "organizationId", "departmentId", "updatedAt")
            VALUES (98301, 'Old Profile', 'old.profile@verify.test', 'teamMember', 'HB-204478',
                    'Analyst', 98002, 98102, now());
            """);

        var provisioned = await Provisioning(StaffResponse(SalaryManagerEmployeeCode: "__HS0286", SalaryManagerEntityCode: "2951"))
            .ProvisionAsync("HB-204478", CancellationToken.None);

        Assert.That(provisioned.Id, Is.EqualTo(98301L));
        Assert.That(await CountAsync("""SELECT count(*) FROM "User" WHERE lower("teamMemberNumber") = 'hb-204478'"""),
            Is.EqualTo(1));
        Assert.That(await CountAsync("""SELECT count(*) FROM "User" WHERE id = 98301 AND "organizationId" = 98001"""),
            Is.EqualTo(1));
    }

    [Test]
    public async Task New_company_is_created_from_his_company_name_even_when_branch_differs()
    {
        var provisioned = await Provisioning(
                StaffResponse(CompanyName: "New Legal Company (Pty) Ltd", Branch: "SANDTON"))
            .ProvisionAsync("HB-204478", CancellationToken.None);
        await using var connection = await DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """SELECT o.name, u."staffBranchCode" FROM "User" u JOIN "Organization" o ON o.id = u."organizationId" WHERE u.id = $1""",
            connection);
        command.Parameters.AddWithValue(provisioned.Id);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.That(await reader.ReadAsync(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(reader.GetString(0), Is.EqualTo("New Legal Company (Pty) Ltd"));
            Assert.That(reader.GetString(1), Is.EqualTo("SANDTON"));
        });
    }

    [Test]
    public async Task Returned_employee_code_must_match_the_request()
    {
        var error = Assert.ThrowsAsync<HisStaffProvisioningService.StaffProvisioningException>(() =>
            Provisioning(StaffResponse(EmployeeCode: "HB-999999")).ProvisionAsync("HB-204478", CancellationToken.None));
        Assert.That(error!.Reason, Is.EqualTo("his_identity_mismatch"));
    }

    [Test]
    public async Task Email_owned_by_another_account_is_rejected()
    {
        await ExecuteAsync("""
            INSERT INTO "User" (name, email, role, "teamMemberNumber", position, "updatedAt")
            VALUES ('Email Owner', 'nomvula@hb.co.za', 'teamMember', 'HB-OTHER', 'Analyst', now())
            """);
        var error = Assert.ThrowsAsync<HisStaffProvisioningService.StaffProvisioningException>(() =>
            Provisioning().ProvisionAsync("HB-204478", CancellationToken.None));
        Assert.That(error!.Reason, Is.EqualTo(HisStaffProvisioningService.ReasonIdentityMismatch));
    }

    [Test]
    public async Task Disabled_existing_account_is_not_reactivated()
    {
        await ExecuteAsync("""
            INSERT INTO "User" (name, email, role, "teamMemberNumber", position,
                                "organizationId", "isActive", "updatedAt")
            VALUES ('Disabled Staff', 'disabled.staff@verify.test', 'teamMember', 'HB-204478',
                    'Analyst', 98001, false, now())
            """);
        var error = Assert.ThrowsAsync<HisStaffProvisioningService.StaffProvisioningException>(() =>
            Provisioning(StaffResponse(Email: "disabled.staff@verify.test")).ProvisionAsync(
                "HB-204478", CancellationToken.None));
        Assert.That(error!.Reason, Is.EqualTo(HisStaffProvisioningService.ReasonIdentityMismatch));
    }

    [Test]
    public async Task His_server_error_is_a_temporary_failure()
    {
        var error = Assert.ThrowsAsync<HisStaffProvisioningService.StaffProvisioningException>(() =>
            Provisioning(new HttpResponseMessage(HttpStatusCode.InternalServerError))
                .ProvisionAsync("HB-204478", CancellationToken.None));
        Assert.That(error!.Reason, Is.EqualTo("his_server_error"));
        Assert.That(Provisioning().IsTemporaryFailure(error.Reason), Is.True);
    }

    private static HttpResponseMessage StaffResponse(
        string EmployeeCode = "HB-204478", string Branch = "HOLLYWOODBETS",
        string Email = "nomvula@hb.co.za", string CompanyName = "Hollywoodbets Group",
        string? SalaryManagerEmployeeCode = "__HS0286", string? SalaryManagerEntityCode = "2951") => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            System.Text.Json.JsonSerializer.Serialize(new
            {
                success = true,
                data = new[]
                {
                    new
                    {
                        employeeCode = EmployeeCode,
                        fullName = "Nomvula Dlamini",
                        email = Email,
                        departmentName = "Marketing",
                        jobTitle = "Senior Brand Manager",
                        companyName = CompanyName,
                        branchName = Branch,
                        managerEmployeeCode = "HB-10001",
                        salaryManagerEmployeeCode = SalaryManagerEmployeeCode,
                        salaryManagerEntityCode = SalaryManagerEntityCode,
                        employmentStatus = "Active",
                        employmentType = "Permanent",
                    },
                },
            }),
            Encoding.UTF8, "application/json"),
    };

    private sealed class FakeHttpClientFactory(HttpResponseMessage response) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(response), disposeHandler: false);
    }

    private sealed class Handler(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            if (!url.StartsWith("https://his.test/staff", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            // The manager verification asks for HB-10001: answer with that
            // manager's own record so the identity check passes.
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri.Query);
            var code = query.TryGetValue("employeeId", out var employeeId) ? employeeId.ToString()
                : query.TryGetValue("employeeCode", out var employeeCodeValue) ? employeeCodeValue.ToString()
                : "";
            if (code == "__HS0286")
            {
                return Envelope(new
                {
                    employeeCode = "__HS0286",
                    fullName = "Michael Collins",
                    email = "michael@hb.co.za",
                    departmentName = "Marketing",
                    jobTitle = "Salary Manager",
                    companyName = "Hollywoodbets Group",
                    branchName = "HOLLYWOODBETS",
                    managerEmployeeCode = "",
                    employmentStatus = "Active",
                    employmentType = "Permanent",
                });
            }

            if (code == "HB-10001")
            {
                return Envelope(new
                {
                    employeeCode = "HB-10001",
                    fullName = "HIS Manager",
                    email = "his.manager@verify.test",
                    departmentName = "Marketing",
                    jobTitle = "Line Manager",
                    companyName = "Hollywoodbets Group",
                    branchName = "HOLLYWOODBETS",
                    managerEmployeeCode = "",
                    employmentStatus = "Active",
                    employmentType = "Permanent",
                });
            }

            // Fresh response per request (the provisioning may retry the
            // alternate query parameter).
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            return new HttpResponseMessage(response.StatusCode)
            {
                Content = new ByteArrayContent(body)
                {
                    Headers = { ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("application/json") },
                },
            };
        }

        private static HttpResponseMessage Envelope(object record) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                System.Text.Json.JsonSerializer.Serialize(new { success = true, data = new[] { record } }),
                Encoding.UTF8, "application/json"),
        };
    }
}
