using System.Net;
using System.Text;
using Backend.Database;
using Backend.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Tests.Integration;

/// <summary>
/// Graph/HIS sign-in synchronization contract (backend architecture audit,
/// Phase 4/8): a matching record applies only HIS-owned fields, identity
/// mismatches block, and missing/incomplete/unavailable upstream records are
/// optional enrichment that preserves the local profile. Uses a disposable
/// PostgreSQL database and a fake HTTP handler; requires TEST_DATABASE_URL.
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed class StaffProfileSyncTests
{
    private const string SyncDb = "ghe_dotnet_staffsync";
    private const long OrgId = 97001;
    private const long DepartmentId = 97101;
    private const long LocalUserId = 97201;
    private const long ManagerUserId = 97202;
    private const string ObjectId = "test-oid-local";

    private static string? _syncUrl;
    private static NpgsqlDataSource? _dataSource;
    private static bool _clusterIgnored;
    private static string _ignoreReason = "TEST_DATABASE_URL not configured; skipping the staff sync fixtures.";

    [OneTimeSetUp]
    public async Task DeploySchemaAsync()
    {
        var clusterUrl = Environment.GetEnvironmentVariable("TEST_DATABASE_URL");
        if (string.IsNullOrWhiteSpace(clusterUrl))
        {
            _clusterIgnored = true;
            return;
        }

        NpgsqlConnectionStringBuilder cluster;
        try
        {
            var parsed = new NpgsqlConnectionStringBuilder(clusterUrl);
            if (string.IsNullOrWhiteSpace(parsed.Host))
            {
                throw new InvalidOperationException("no host");
            }

            cluster = WithDatabase(parsed, "postgres");
        }
        catch (Exception exception)
        {
            _clusterIgnored = true;
            _ignoreReason = $"TEST_DATABASE_URL is not a usable PostgreSQL URL ({exception.GetType().Name}).";
            return;
        }

        try
        {
            await using var adminConnection = await NpgsqlDataSource
                .Create(ToUrl(WithDatabase(cluster, "postgres")))
                .OpenConnectionAsync();
            await using (var drop = new NpgsqlCommand(
                $"DROP DATABASE IF EXISTS \"{SyncDb}\" WITH (FORCE)", adminConnection))
            {
                await drop.ExecuteNonQueryAsync();
            }

            await using (var create = new NpgsqlCommand(
                $"CREATE DATABASE \"{SyncDb}\"", adminConnection))
            {
                await create.ExecuteNonQueryAsync();
            }
        }
        catch (PostgresException exception) when (exception.SqlState == "42501")
        {
            _clusterIgnored = true;
            _ignoreReason = "TEST_DATABASE_URL credentials cannot create disposable databases (CREATEDB required).";
            return;
        }

        _syncUrl = ToUrl(WithDatabase(cluster, SyncDb));
        _dataSource = NpgsqlDataSource.Create(_syncUrl);
        await PostgresMigrationRunner.RunAsync(_dataSource, NullLogger.Instance, CancellationToken.None);
    }

    [SetUp]
    public async Task ResetFixtureAsync()
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            -- Provisioning creates auto-id users; clear every user of the
            -- fixture organizations before recreating the fixture rows.
            DELETE FROM "User" WHERE "organizationId" IN (97001, 97002)
               OR id IN (97201, 97202, 97203, 97204);
            DELETE FROM "Department" WHERE id IN (97101, 97102);
            DELETE FROM "Organization" WHERE id IN (97001, 97002);

            INSERT INTO "Organization" (id, name, "shortCode", "updatedAt")
            VALUES (97001, 'Hollywoodbets Group', 'HB', now()), (97002, 'Other Sync Org', 'OS', now());
            INSERT INTO "Department" (id, "organizationId", name, "updatedAt")
            VALUES (97101, 97001, 'Marketing', now());
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position,
                                "organizationId", "departmentId", "managerId", "updatedAt")
            VALUES (97201, 'Sync User', 'sync.user@verify.test', 'teamMember', 'HB-204478',
                    'Junior Analyst', 97001, 97101, NULL, now()),
                   (97202, 'Sync Manager', 'sync.manager@verify.test', 'approver', 'HB-10001',
                    'Line Manager', 97001, 97101, NULL, now());
            """, connection);
        await command.ExecuteNonQueryAsync();
    }

    [Test]
    public async Task Matching_record_applies_only_his_owned_fields()
    {
        var service = Service(_ => StaffResponse());
        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);

        var profile = await ReadProfileAsync(LocalUserId);
        Assert.Multiple(() =>
        {
            Assert.That(profile.Name, Is.EqualTo("Nomvula Dlamini"));
            Assert.That(profile.TeamMemberNumber, Is.EqualTo("HB-204478"));
            Assert.That(profile.DepartmentId, Is.EqualTo(DepartmentId));
            Assert.That(profile.Position, Is.EqualTo("Senior Brand Manager"));
            Assert.That(profile.OrganizationId, Is.EqualTo(OrgId));
            Assert.That(profile.BranchCode, Is.EqualTo("HOLLYWOODBETS"));
            Assert.That(profile.EmploymentStatus, Is.EqualTo("Active"));
            Assert.That(profile.EmploymentType, Is.EqualTo("Permanent"));
            Assert.That(profile.ManagerId, Is.EqualTo(ManagerUserId));
            Assert.That(profile.SyncedAt, Is.Not.Null);
            // Application-owned fields are untouched.
            Assert.That(profile.Role, Is.EqualTo("teamMember"));
            Assert.That(profile.IsActive, Is.True);
            Assert.That(profile.ProviderSubject, Is.Null);
        });
    }

    [Test]
    public async Task Organization_comes_from_company_name_while_branch_is_stored_separately()
    {
        var service = Service(_ => StaffResponse(Branch: "NOT AN ORGANIZATION KEY"));
        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);

        var profile = await ReadProfileAsync(LocalUserId);
        Assert.Multiple(() =>
        {
            Assert.That(profile.OrganizationId, Is.EqualTo(OrgId));
            Assert.That(profile.BranchCode, Is.EqualTo("NOT AN ORGANIZATION KEY"));
        });
    }

    [Test]
    public async Task Line_manager_code_is_not_used_when_salary_manager_is_missing()
    {
        var service = Service(_ => StaffResponse(
            ManagerCode: "HB-10001", SalaryManagerEmployeeCode: "", SalaryManagerEntityCode: ""));
        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);

        Assert.That((await ReadProfileAsync(LocalUserId)).ManagerId, Is.Null);
    }

    [Test]
    public async Task Existing_openid_user_is_reconciled_by_stored_employee_code_without_graph_token()
    {
        var service = Service(_ => StaffResponse());
        await service.SyncAsync(LocalUserId, ObjectId, null, CancellationToken.None);

        var profile = await ReadProfileAsync(LocalUserId);
        Assert.Multiple(() =>
        {
            Assert.That(profile.Name, Is.EqualTo("Nomvula Dlamini"));
            Assert.That(profile.Position, Is.EqualTo("Senior Brand Manager"));
            Assert.That(profile.SyncedAt, Is.Not.Null);
        });
    }

    [Test]
    public async Task Salary_manager_employee_code_is_used_for_approval_link()
    {
        await ExecuteAsync("""
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position,
                                 "organizationId", "departmentId", "updatedAt")
            VALUES (97204, 'Old Salary Manager', 'old.salary@verify.test', 'approver', '__HS0286',
                    'Finance Manager', 97001, 97101, now());
            """);
        var service = Service(request =>
        {
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri!.Query);
            var code = query.TryGetValue("employeeId", out var employeeId) ? employeeId.ToString() : "";
            return code == "__HS0286"
                ? Json(new
                {
                    success = true,
                    data = new[]
                    {
                        new
                        {
                            employeeCode = "__HS0286",
                            fullName = "Michael Collins",
                            email = "michael@verify.test",
                            departmentName = "Marketing",
                            jobTitle = "Salary Manager",
                            companyName = "Hollywoodbets Group",
                            branchName = "HOLLYWOODBETS",
                        },
                    },
                })
                : StaffResponse(SalaryManagerEmployeeCode: "__HS0286", SalaryManagerEntityCode: "2951");
        });

        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);

        var profile = await ReadProfileAsync(LocalUserId);
        Assert.That(profile.ManagerId, Is.EqualTo(97204L));
        Assert.That(await ReadScalarIntAsync(
            """SELECT count(*) FROM "User" WHERE id = 97204 AND name = 'Old Salary Manager'"""), Is.EqualTo(1),
            "approver details are refreshed when that manager signs in");
    }

    [Test]
    public async Task Salary_manager_profile_is_reconciled_when_the_manager_signs_in()
    {
        await ExecuteAsync("""
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position,
                                 "organizationId", "departmentId", "updatedAt")
            VALUES (97204, 'Old Salary Manager', 'old.salary@verify.test', 'approver', '__HS0286',
                    'Finance Manager', 97001, 97101, now());
            """);
        var service = Service(request =>
        {
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri!.Query);
            var code = query.TryGetValue("employeeId", out var employeeId) ? employeeId.ToString() : "";
            return code == "__HS0286"
                ? Json(new
                {
                    success = true,
                    data = new[]
                    {
                        new
                        {
                            employeeCode = "__HS0286",
                            fullName = "Michael Collins",
                            email = "michael@verify.test",
                            departmentName = "Marketing",
                            jobTitle = "Salary Manager",
                            companyName = "Hollywoodbets Group",
                            branchName = "HOLLYWOODBETS",
                            managerEmployeeCode = "",
                        },
                    },
                })
                : StaffResponse(EmployeeCode: null);
        });

        await service.SyncAsync(97204, "salary-manager-oid", null, CancellationToken.None);

        Assert.That(await ReadScalarIntAsync(
            """SELECT count(*) FROM "User" WHERE id = 97204 AND name = 'Michael Collins' AND email = 'michael@verify.test'"""),
            Is.EqualTo(1));
    }

    [Test]
    public async Task Repeated_sync_is_idempotent()
    {
        var service = Service(_ => StaffResponse());
        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);
        var first = await ReadProfileAsync(LocalUserId);
        var updatedAt = await ReadScalarDateTimeAsync("""SELECT "updatedAt" FROM "User" WHERE id = 97201""");
        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);
        var second = await ReadProfileAsync(LocalUserId);
        var updatedAtAfterReconcile = await ReadScalarDateTimeAsync(
            """SELECT "updatedAt" FROM "User" WHERE id = 97201""");

        Assert.Multiple(() =>
        {
            Assert.That(second.Name, Is.EqualTo(first.Name));
            Assert.That(second.Position, Is.EqualTo(first.Position));
            Assert.That(second.DepartmentId, Is.EqualTo(first.DepartmentId));
            Assert.That(second.ManagerId, Is.EqualTo(first.ManagerId));
            Assert.That(second.SyncedAt, Is.Not.Null);
            Assert.That(second.SyncedAt!.Value,
                Is.GreaterThanOrEqualTo(first.SyncedAt ?? DateTime.MinValue));
            Assert.That(updatedAtAfterReconcile, Is.EqualTo(updatedAt),
                "an up-to-date HIS profile does not trigger a database update");
        });
    }

    [Test]
    public async Task Graph_request_selects_employee_id_for_first_login_provisioning()
    {
        HttpRequestMessage? graphRequest = null;
        var service = Service(
            _ => StaffResponse(),
            request =>
            {
                graphRequest = request;
                return Json(new { id = ObjectId, employeeId = "HB-204478" });
            });

        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);

        Assert.That(graphRequest?.RequestUri?.AbsolutePath, Is.EqualTo("/v1.0/me"));
        Assert.That(graphRequest?.RequestUri?.Query, Is.EqualTo("?$select=id,employeeId"));
    }

    [Test]
    public async Task Graph_object_mismatch_blocks_without_changes()
    {
        var service = Service(
            _ => StaffResponse(),
            _ => Json(new { id = "different-object-id", employeeId = "HB-204478" }));
        var error = Assert.ThrowsAsync<DomainException>(() =>
            service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(403));
        Assert.That((await ReadProfileAsync(LocalUserId)).Position, Is.EqualTo("Junior Analyst"));
    }

    [TestCase("unauthorized")]
    [TestCase("malformed")]
    [TestCase("missing-employee-id")]
    public async Task Graph_failures_are_optional(string scenario)
    {
        var service = Service(_ => StaffResponse(), _ => scenario switch
        {
            "unauthorized" => new HttpResponseMessage(HttpStatusCode.Unauthorized),
            "malformed" => Json("not an object"),
            _ => Json(new { id = ObjectId }),
        });

        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);
        Assert.That((await ReadProfileAsync(LocalUserId)).Position, Is.EqualTo("Junior Analyst"));
    }

    [Test]
    public async Task Graph_timeout_is_optional()
    {
        var service = Service(_ => StaffResponse(), _ => throw new TaskCanceledException());
        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);
        Assert.That((await ReadProfileAsync(LocalUserId)).Position, Is.EqualTo("Junior Analyst"));
    }

    [Test]
    public async Task His_employee_code_mismatch_blocks_without_changes()
    {
        var service = Service(_ => StaffResponse(EmployeeCode: "HB-999999"));
        var error = Assert.ThrowsAsync<DomainException>(() =>
            service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(403));
        Assert.That((await ReadProfileAsync(LocalUserId)).Position, Is.EqualTo("Junior Analyst"));
    }

    [TestCase("unauthorized")]
    [TestCase("forbidden")]
    [TestCase("rate-limited")]
    [TestCase("server-error")]
    [TestCase("malformed")]
    public async Task His_failures_are_optional(string scenario)
    {
        var service = Service(_ => scenario switch
        {
            "unauthorized" => new HttpResponseMessage(HttpStatusCode.Unauthorized),
            "forbidden" => new HttpResponseMessage(HttpStatusCode.Forbidden),
            "rate-limited" => new HttpResponseMessage(HttpStatusCode.TooManyRequests),
            "server-error" => new HttpResponseMessage(HttpStatusCode.InternalServerError),
            _ => Json("not an envelope"),
        });

        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);
        var profile = await ReadProfileAsync(LocalUserId);
        Assert.Multiple(() =>
        {
            Assert.That(profile.Position, Is.EqualTo("Junior Analyst"));
            Assert.That(profile.SyncedAt, Is.Null);
        });
    }

    [Test]
    public async Task His_timeout_is_optional()
    {
        var service = Service(_ => throw new TaskCanceledException());
        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);
        Assert.That((await ReadProfileAsync(LocalUserId)).Position, Is.EqualTo("Junior Analyst"));
    }

    [Test]
    public async Task His_ambiguous_payload_blocks()
    {
        var service = Service(_ => Json(new
        {
            success = true,
            data = new[] { StaffRecord("HB-204478"), StaffRecord("HB-204478") },
        }));
        var error = Assert.ThrowsAsync<DomainException>(() =>
            service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(403));
    }

    [Test]
    public async Task His_incomplete_payload_is_optional()
    {
        var service = Service(_ => Json(new
        {
            success = true,
            data = new[] { new { employeeCode = "HB-204478", fullName = "Nomvula Dlamini" } },
        }));
        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);
        Assert.That((await ReadProfileAsync(LocalUserId)).Position, Is.EqualTo("Junior Analyst"));
    }

    [Test]
    public async Task New_company_is_created_from_his_company_name_and_branch_stays_separate()
    {
        var service = Service(_ => StaffResponse(CompanyName: "New Legal Company (Pty) Ltd", Branch: "SANDTON"));
        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);

        var profile = await ReadProfileAsync(LocalUserId);
        Assert.Multiple(() =>
        {
            Assert.That(profile.Position, Is.EqualTo("Senior Brand Manager"));
            Assert.That(profile.OrganizationId, Is.Not.EqualTo(OrgId));
            Assert.That(profile.BranchCode, Is.EqualTo("SANDTON"));
        });
    }

    [Test]
    public async Task Missing_his_record_is_optional_and_preserves_the_profile()
    {
        var service = Service(_ => StaffResponse(EmployeeCode: null));
        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);
        var profile = await ReadProfileAsync(LocalUserId);
        Assert.Multiple(() =>
        {
            Assert.That(profile.Position, Is.EqualTo("Junior Analyst"));
            Assert.That(profile.SyncedAt, Is.Null);
        });
    }

    [Test]
    public async Task Manager_resolution_is_safe_for_missing_and_cross_org_codes()
    {
        // Cross-org: the same code exists in another organization, but the
        // scoped resolution must only consider the declarer's organization.
        // (Ambiguity inside one organization is impossible: the scoped
        // team-member-number unique constraint forbids duplicates.)
        await ExecuteAsync("""
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position,
                                "organizationId", "updatedAt")
            VALUES (97203, 'Other Org Manager', 'other.manager@verify.test', 'approver', 'HB-10001',
                    'Line Manager', 97002, now())
            """);
        var crossOrg = Service(_ => StaffResponse(SalaryManagerEmployeeCode: "HB-10001"));
        await crossOrg.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);
        Assert.That((await ReadProfileAsync(LocalUserId)).ManagerId, Is.EqualTo(ManagerUserId));

        // Missing: no local user carries the code in any organization.
        var missing = Service(_ => StaffResponse(SalaryManagerEmployeeCode: "HB-404404"));
        await missing.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);
        Assert.That((await ReadProfileAsync(LocalUserId)).ManagerId, Is.Null);
    }

    [Test]
    public async Task First_login_creates_a_least_privilege_account()
    {
        var service = Service(
            _ => StaffResponse(EmployeeCode: "HB-99999", ManagerCode: "",
                SalaryManagerEmployeeCode: "", SalaryManagerEntityCode: ""),
            GraphResponder("HB-99999"));
        var id = await service.ProvisionAsync(ObjectId, "graph-token", CancellationToken.None);
        Assert.That(id, Is.Not.Null);

        var profile = await ReadProfileAsync(id!.Value);
        Assert.Multiple(() =>
        {
            Assert.That(profile.Role, Is.EqualTo("teamMember"));
            Assert.That(profile.IsActive, Is.True);
            Assert.That(profile.ProviderSubject, Is.EqualTo(ObjectId));
            Assert.That(profile.Position, Is.EqualTo("Senior Brand Manager"));
            Assert.That(profile.DepartmentId, Is.EqualTo(DepartmentId));
            Assert.That(profile.OrganizationId, Is.EqualTo(OrgId));
        });
    }

    [Test]
    public async Task Openid_onboarding_reconciles_existing_employee_to_his_company()
    {
        await ExecuteAsync("""
            INSERT INTO "Department" (id, "organizationId", name, "updatedAt")
            VALUES (97102, 97002, 'Marketing', now());
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position,
                                 "organizationId", "departmentId", "updatedAt")
            VALUES (97203, 'Old Profile', 'old.profile@verify.test', 'approver', 'HB-99999',
                    'Analyst', 97002, 97102, now());
            """);

        var service = Service(
            _ => StaffResponse(EmployeeCode: "HB-99999", Branch: "OTHERBRANCH",
                ManagerCode: "", SalaryManagerEmployeeCode: "", SalaryManagerEntityCode: ""),
            GraphResponder("HB-99999"));
        var id = await service.ProvisionAsync(ObjectId, "graph-token", CancellationToken.None);

        Assert.That(id, Is.EqualTo(97203L));
        var profile = await ReadProfileAsync(97203);
        Assert.Multiple(() =>
        {
            Assert.That(profile.OrganizationId, Is.EqualTo(OrgId));
            Assert.That(profile.Role, Is.EqualTo("approver"), "HIS does not replace the local role");
        });
        Assert.That(await ReadScalarIntAsync(
            """SELECT count(*) FROM "User" WHERE lower("teamMemberNumber") = 'hb-99999'"""), Is.EqualTo(1));
    }

    [Test]
    public async Task First_login_links_a_unique_unlinked_employee()
    {
        var service = Service(_ => StaffResponse());
        var id = await service.ProvisionAsync(ObjectId, "graph-token", CancellationToken.None);
        Assert.That(id, Is.EqualTo(LocalUserId));

        var profile = await ReadProfileAsync(LocalUserId);
        Assert.Multiple(() =>
        {
            Assert.That(profile.ProviderSubject, Is.EqualTo(ObjectId));
            Assert.That(profile.Role, Is.EqualTo("teamMember"), "linking preserves the local role");
            Assert.That(profile.ManagerId, Is.EqualTo(ManagerUserId));
        });
    }

    [Test]
    public async Task First_login_is_idempotent_for_a_linked_subject()
    {
        var service = Service(_ => StaffResponse());
        var first = await service.ProvisionAsync(ObjectId, "graph-token", CancellationToken.None);
        var second = await service.ProvisionAsync(ObjectId, "graph-token", CancellationToken.None);
        Assert.That(second, Is.EqualTo(first));
        Assert.That(await CountUsersAsync(), Is.EqualTo(2));
    }

    [Test]
    public async Task First_login_blocks_an_inactive_employee()
    {
        await ExecuteAsync("""UPDATE "User" SET "isActive" = false WHERE id = 97201""");
        var service = Service(_ => StaffResponse());
        var error = Assert.ThrowsAsync<DomainException>(() =>
            service.ProvisionAsync(ObjectId, "graph-token", CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(403));
    }

    [Test]
    public async Task First_login_blocks_an_email_owned_by_another_account()
    {
        await ExecuteAsync("""
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position, "updatedAt")
            VALUES (97204, 'Other Owner', 'nomvula@hb.co.za', 'teamMember', 'OO-4', 'Analyst', now())
            """);
        var service = Service(_ => StaffResponse());
        var error = Assert.ThrowsAsync<DomainException>(() =>
            service.ProvisionAsync(ObjectId, "graph-token", CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(403));
    }

    [Test]
    public async Task First_login_returns_null_without_a_his_record()
    {
        var service = Service(_ => StaffResponse(EmployeeCode: null));
        Assert.That(await service.ProvisionAsync(ObjectId, "graph-token", CancellationToken.None), Is.Null);
    }

    [Test]
    public async Task First_login_blocks_a_graph_object_mismatch()
    {
        var service = Service(
            _ => StaffResponse(),
            _ => Json(new { id = "different-object-id", employeeId = "HB-204478" }));
        var error = Assert.ThrowsAsync<DomainException>(() =>
            service.ProvisionAsync(ObjectId, "graph-token", CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(403));
    }

    [Test]
    public async Task Salary_manager_from_stale_organization_is_reconciled_from_his_company()
    {
        await ExecuteAsync("""
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position,
                                 "organizationId", "departmentId", "updatedAt")
            VALUES (97204, 'Old Salary Manager', 'michael@verify.test', 'approver', '__HS0286',
                    'Old Position', 97002, NULL, now());
            """);
        var service = Service(request =>
        {
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri!.Query);
            var code = query.TryGetValue("employeeId", out var employeeId) ? employeeId.ToString() : "";
            return code == "__HS0286"
                ? Json(new
                {
                    success = true,
                    data = new[]
                    {
                        new
                        {
                            employeeCode = "__HS0286",
                            fullName = "Michael Collins",
                            email = "michael@verify.test",
                            departmentName = "Marketing",
                            jobTitle = "Salary Manager",
                            companyName = "Hollywoodbets Group",
                            branchName = "HOLLYWOODBETS",
                        },
                    },
                })
                : StaffResponse(SalaryManagerEmployeeCode: "__HS0286");
        });

        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);

        var profile = await ReadProfileAsync(LocalUserId);
        var manager = await ReadProfileAsync(97204);
        Assert.Multiple(() =>
        {
            Assert.That(profile.ManagerId, Is.EqualTo(97204));
            Assert.That(manager.Name, Is.EqualTo("Michael Collins"));
            Assert.That(manager.OrganizationId, Is.EqualTo(OrgId));
        });
    }

    [Test]
    public async Task Concurrent_first_login_creates_one_account()
    {
        var service = Service(_ => StaffResponse(EmployeeCode: "HB-99999"), GraphResponder("HB-99999"));
        var results = await Task.WhenAll(
            service.ProvisionAsync(ObjectId, "graph-token", CancellationToken.None),
            service.ProvisionAsync(ObjectId, "graph-token", CancellationToken.None));
        Assert.Multiple(() =>
        {
            Assert.That(results[0], Is.Not.Null);
            Assert.That(results[1], Is.EqualTo(results[0]));
        });
    }

    [Test]
    public async Task Missing_manager_is_provisioned_without_changing_the_stored_role()
    {
        var service = Service(request =>
        {
            var code = RequestedEmployeeCode(request);
            return StaffResponse(
                EmployeeCode: code,
                SalaryManagerEmployeeCode: code == "HB-204478" ? "HB-77777" : "",
                Email: $"staff-{code}@hb.co.za");
        });
        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);

        var profile = await ReadProfileAsync(LocalUserId);
        Assert.That(profile.ManagerId, Is.Not.Null);
        var manager = await ReadProfileAsync(profile.ManagerId!.Value);
        Assert.Multiple(() =>
        {
            Assert.That(manager.Role, Is.EqualTo("teamMember"));
            Assert.That(manager.IsActive, Is.True);
            Assert.That(manager.OrganizationId, Is.EqualTo(OrgId));
        });
    }

    [Test]
    public async Task Inactive_manager_is_not_linked()
    {
        await ExecuteAsync("""UPDATE "User" SET "isActive" = false WHERE id = 97202""");
        var service = Service(_ => StaffResponse());
        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);
        Assert.That((await ReadProfileAsync(LocalUserId)).ManagerId, Is.Null);
    }

    [Test]
    public async Task His_redirect_is_rejected_instead_of_followed()
    {
        var service = Service(_ => new HttpResponseMessage(HttpStatusCode.Redirect));
        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);
        Assert.That((await ReadProfileAsync(LocalUserId)).Position, Is.EqualTo("Junior Analyst"));
    }

    [Test]
    public async Task Manager_with_conflicting_email_is_not_linked()
    {
        var service = Service(request =>
        {
            var code = RequestedEmployeeCode(request);
            return code == "HB-204478"
                ? StaffResponse(SalaryManagerEmployeeCode: "HB-88888")
                : StaffResponse(EmployeeCode: code, Email: "sync.manager@verify.test", SalaryManagerEmployeeCode: "");
        });
        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);
        Assert.That((await ReadProfileAsync(LocalUserId)).ManagerId, Is.Null);
    }

    [Test]
    public async Task Manager_from_another_organization_company_is_not_linked()
    {
        var service = Service(request =>
        {
            var code = RequestedEmployeeCode(request);
            return code == "HB-204478"
                ? StaffResponse(SalaryManagerEmployeeCode: "HB-88888")
                : StaffResponse(EmployeeCode: code, CompanyName: "Other Company", Branch: "HOLLYWOODBETS",
                    Email: $"staff-{code}@hb.co.za", SalaryManagerEmployeeCode: "");
        });
        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);
        Assert.That((await ReadProfileAsync(LocalUserId)).ManagerId, Is.Null);
    }

    [Test]
    public async Task Concurrent_manager_provisioning_links_one_account()
    {
        var service = Service(request =>
        {
            var code = RequestedEmployeeCode(request);
            return StaffResponse(
                EmployeeCode: code,
                SalaryManagerEmployeeCode: code == "HB-204478" ? "HB-77777" : "",
                Email: $"staff-{code}@hb.co.za");
        });
        await Task.WhenAll(
            service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None),
            service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None));

        var managerRows = await CountByTeamMemberNumberAsync("HB-77777");
        var declarer = await ReadProfileAsync(LocalUserId);
        Assert.Multiple(() =>
        {
            Assert.That(managerRows, Is.EqualTo(1));
            Assert.That(declarer.ManagerId, Is.Not.Null);
        });
    }

    private static async Task<long> CountByTeamMemberNumberAsync(string code)
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """SELECT count(*) FROM "User" WHERE lower(trim("teamMemberNumber")) = lower($1)""", connection);
        command.Parameters.AddWithValue(code);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [Test]
    public async Task Email_owned_by_another_account_blocks()
    {
        await ExecuteAsync("""
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position, "updatedAt")
            VALUES (97204, 'Other Owner', 'taken@verify.test', 'teamMember', 'OO-4', 'Analyst', now())
            """);
        var service = Service(_ => StaffResponse(Email: "taken@verify.test"));
        var error = Assert.ThrowsAsync<DomainException>(() =>
            service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(403));
    }

    [Test]
    public async Task Employee_code_owned_by_another_account_blocks()
    {
        await ExecuteAsync("""UPDATE "User" SET "teamMemberNumber" = 'HB-OTHER' WHERE id = 97201""");
        var service = Service(_ => StaffResponse());
        var error = Assert.ThrowsAsync<DomainException>(() =>
            service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(403));
    }

    [Test]
    public async Task Diagnostics_never_include_tokens_claims_or_profile_values()
    {
        var capture = new CapturingLogger<StaffProfileSyncService>();
        var service = Service(_ => StaffResponse(), logger: capture);
        await service.SyncAsync(LocalUserId, ObjectId, "secret-graph-token", CancellationToken.None);

        Assert.That(capture.Messages, Has.Some.Contains("Staff sync"));
        foreach (var message in capture.Messages)
        {
            Assert.Multiple(() =>
            {
                Assert.That(message, Does.Not.Contain("secret-graph-token"));
                Assert.That(message, Does.Not.Contain("nomvula@hb.co.za"));
                Assert.That(message, Does.Not.Contain("Nomvula Dlamini"));
                Assert.That(message, Does.Not.Contain("HB-204478"));
                Assert.That(message, Does.Not.Contain(ObjectId));
            });
        }
    }

    private static StaffProfileSyncService Service(
        Func<HttpRequestMessage, HttpResponseMessage> his,
        Func<HttpRequestMessage, HttpResponseMessage>? graph = null,
        ILogger<StaffProfileSyncService>? logger = null)
    {
        var handler = new RoutingHandler(his, graph ?? (_ => Json(new { id = ObjectId, employeeId = "HB-204478" })));
        return new StaffProfileSyncService(
            new FakeHttpClientFactory(handler),
            Source(),
            new StaticConfiguration(new Dictionary<string, string?>
            {
                ["HIS_BASE_URL"] = "https://his.test/staff",
                ["HIS_ALLOWED_HOSTS"] = "his.test",
                ["HIS_TOKEN"] = "test-his-token",
                ["OIDC_ISSUER"] = "https://login.test/ghe",
            }),
            logger);
    }

    private static HttpResponseMessage StaffResponse(
        string? EmployeeCode = "HB-204478", string ManagerCode = "HB-10001",
        string Email = "nomvula@hb.co.za", string Branch = "HOLLYWOODBETS",
        string CompanyName = "Hollywoodbets Group", string? SalaryManagerEmployeeCode = "HB-10001",
        string? SalaryManagerEntityCode = "2951")
    {
        if (EmployeeCode is null)
        {
            return Json(new { success = false, data = Array.Empty<object>() });
        }

        return Json(new { success = true, data = new[] { StaffRecord(EmployeeCode, ManagerCode, Email, Branch,
            CompanyName, SalaryManagerEmployeeCode, SalaryManagerEntityCode) } });
    }

    private static object StaffRecord(
        string EmployeeCode, string ManagerCode = "HB-10001",
        string Email = "nomvula@hb.co.za", string Branch = "HOLLYWOODBETS",
        string CompanyName = "Hollywoodbets Group", string? SalaryManagerEmployeeCode = "HB-10001",
        string? SalaryManagerEntityCode = "2951") => new
    {
        employeeCode = EmployeeCode,
        fullName = "Nomvula Dlamini",
        email = Email,
        departmentName = "Marketing",
        jobTitle = "Senior Brand Manager",
        companyName = CompanyName,
        branchName = Branch,
        managerEmployeeCode = ManagerCode,
        salaryManagerEmployeeCode = SalaryManagerEmployeeCode,
        salaryManagerEntityCode = SalaryManagerEntityCode,
        employmentStatus = "Active",
        employmentType = "Permanent",
        terminationDate = "0001-01-01T00:00:00Z",
    };

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            body is string text ? text : System.Text.Json.JsonSerializer.Serialize(body),
            Encoding.UTF8, "application/json"),
    };

    private static Func<HttpRequestMessage, HttpResponseMessage> GraphResponder(string employeeId) =>
        _ => Json(new { id = ObjectId, employeeId });

    private static string RequestedEmployeeCode(HttpRequestMessage request)
    {
        foreach (var part in request.RequestUri!.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pieces = part.Split('=', 2);
            if (pieces.Length == 2 && pieces[0] is "employeeId" or "employeeCode")
            {
                return Uri.UnescapeDataString(pieces[1]);
            }
        }

        return "";
    }

    private static async Task<long> CountUsersAsync()
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""SELECT count(*) FROM "User" """, connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private sealed record Profile(
        string Name, string TeamMemberNumber, long? DepartmentId, string Position,
        long? OrganizationId, string? BranchCode, string? EmploymentStatus,
        string? EmploymentType, long? ManagerId, DateTime? SyncedAt, string Role,
        bool IsActive, string? ProviderSubject);

    private static async Task<Profile> ReadProfileAsync(long id)
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            SELECT name, "teamMemberNumber", "departmentId", position, "organizationId",
                   "staffBranchCode", "staffEmploymentStatus", "staffEmploymentType",
                   "managerId", "staffProfileSyncedAt", role, "isActive", "providerSubject"
            FROM "User" WHERE id = $1
            """, connection);
        command.Parameters.AddWithValue(id);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return new Profile(
            reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt64(2),
            reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetInt64(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetInt64(8),
            reader.IsDBNull(9) ? null : reader.GetDateTime(9),
            reader.GetString(10), reader.GetBoolean(11),
            reader.IsDBNull(12) ? null : reader.GetString(12));
    }

    private static async Task ExecuteAsync(string sql)
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> ReadScalarIntAsync(string sql)
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<DateTime> ReadScalarDateTimeAsync(string sql)
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (DateTime)(await command.ExecuteScalarAsync())!;
    }

    private static NpgsqlDataSource Source()
    {
        if (_clusterIgnored)
        {
            Assert.Ignore(_ignoreReason);
        }

        return _dataSource!;
    }

    private static NpgsqlConnectionStringBuilder WithDatabase(NpgsqlConnectionStringBuilder source, string database) =>
        new()
        {
            Host = source.Host,
            Port = source.Port,
            Username = source.Username,
            Password = source.Password,
            SslMode = source.SslMode,
            Database = database,
        };

    private static string ToUrl(NpgsqlConnectionStringBuilder builder) => builder.ConnectionString;

    [OneTimeTearDown]
    public async Task DisposeDataSourceAsync()
    {
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
            _dataSource = null;
        }
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RoutingHandler(
        Func<HttpRequestMessage, HttpResponseMessage> his,
        Func<HttpRequestMessage, HttpResponseMessage> graph) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            if (url.StartsWith("https://graph.microsoft.com/v1.0/me", StringComparison.Ordinal))
            {
                return Task.FromResult(graph(request));
            }

            if (url.StartsWith("https://his.test/staff", StringComparison.Ordinal))
            {
                return Task.FromResult(his(request));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class StaticConfiguration(IReadOnlyDictionary<string, string?> values) : IConfiguration
    {
        public string? this[string key]
        {
            get => values.TryGetValue(key, out var value) ? value : null;
            set => throw new NotSupportedException();
        }

        public IConfigurationSection GetSection(string key) => throw new NotSupportedException();

        public IEnumerable<IConfigurationSection> GetChildren() => [];

        public Microsoft.Extensions.Primitives.IChangeToken GetReloadToken() =>
            new Microsoft.Extensions.Primitives.CancellationChangeToken(new CancellationToken(canceled: true));
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }
}
