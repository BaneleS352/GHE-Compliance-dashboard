using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Tests.Integration;

/// <summary>
/// Host-level API contracts on a disposable PostgreSQL database:
/// - worker health endpoint shape and disabled-integration state;
/// - first-login onboarding is reachable only through /api/auth/me;
/// - a rejected token never reaches the onboarding/Graph path;
/// - local-auth start/verify budgets are independent and reset on success;
/// - a database constraint violation maps to a stable 400 contract.
/// Authentication is a test scheme (the real provider boundary is covered by
/// OidcTokenBoundaryTests); requires TEST_DATABASE_URL.
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed class ApiHostTests
{
    private const string HostDb = "ghe_dotnet_api_host";
    private const long OrgId = 94001;

    private static string? _databaseUrl;
    private static bool _clusterIgnored;
    private static string _ignoreReason = "TEST_DATABASE_URL not configured; skipping the API host fixtures.";
    private static WebApplicationFactory<Program>? _factory;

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
                $"DROP DATABASE IF EXISTS \"{HostDb}\" WITH (FORCE)", adminConnection))
            {
                await drop.ExecuteNonQueryAsync();
            }

            await using (var create = new NpgsqlCommand(
                $"CREATE DATABASE \"{HostDb}\"", adminConnection))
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

        _databaseUrl = ToUrl(WithDatabase(cluster, HostDb));
        await using (var source = NpgsqlDataSource.Create(_databaseUrl))
        {
            await Backend.Database.PostgresMigrationRunner.RunAsync(
                source, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
            await using var connection = await source.OpenConnectionAsync();
            await using var seed = new NpgsqlCommand("""
                INSERT INTO "Organization" (id, name, "shortCode", "updatedAt")
                VALUES (94001, 'Host Org', 'HB', now());
                INSERT INTO "Department" (id, "organizationId", name, "updatedAt")
                VALUES (94101, 94001, 'Marketing', now());
                """, connection);
            await seed.ExecuteNonQueryAsync();
        }

        _factory = new ApiFactory(_databaseUrl!);
    }

    [TearDown]
    public async Task CleanupCreatedRowsAsync()
    {
        if (_clusterIgnored)
        {
            return;
        }

        await using var connection = await ConnectionAsync();
        await using var command = new NpgsqlCommand("""
            DELETE FROM "User" WHERE "organizationId" = 94001 AND id NOT IN (94202, 94203, 94204);
            DELETE FROM "LocalAuthChallenge" WHERE "userId" = 94204;
            DELETE FROM "User" WHERE id = 94204;
            DELETE FROM "User" WHERE "organizationId" = 94002 OR id = 94250;
            DELETE FROM "Organization" WHERE id = 94002;
            DELETE FROM "Department" WHERE "organizationId" = 94001 AND id <> 94101;
            UPDATE "User" SET "providerSubject" = NULL, "providerIssuer" = NULL WHERE id IN (94202, 94203);
            """, connection);
        await command.ExecuteNonQueryAsync();
    }

    [Test]
    public async Task Worker_health_reports_aggregate_state_without_payloads()
    {
        using var client = Factory().CreateClient();
        using var response = await client.GetAsync("/api/health/workers");
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);

        var workers = document.RootElement.GetProperty("workers").EnumerateArray()
            .Select(worker => worker.GetProperty("name").GetString())
            .ToList();
        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(workers, Is.EquivalentTo(new[] { "attachment-cleanup", "email-outbox" }));
            Assert.That(document.RootElement.GetProperty("alerts").ValueKind, Is.EqualTo(JsonValueKind.Object));
            Assert.That(body, Does.Not.Contain("recipient"), "no queue payloads or addresses are exposed");
        });
    }

    [Test]
    public async Task Unknown_subject_is_denied_elsewhere_and_onboards_only_at_me()
    {
        const string subject = "oid-unlinked-host";
        FakeHttpClientFactory.GraphCalls = 0;
        using var client = Factory().CreateClient();

        using var denied = new HttpRequestMessage(HttpMethod.Get, "/api/declarations");
        denied.Headers.Add("X-Test-Oid", subject);
        using var deniedResponse = await client.SendAsync(denied);
        Assert.That(deniedResponse.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

        using var noToken = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        noToken.Headers.Add("X-Test-Oid", subject);
        using var noTokenResponse = await client.SendAsync(noToken);
        Assert.That(noTokenResponse.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden),
            "onboarding needs the delegated Graph token");

        using var me = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        me.Headers.Add("X-Test-Oid", subject);
        me.Headers.Add("X-Microsoft-Graph-Token", "graph-token");
        using var meResponse = await client.SendAsync(me);
        var meBody = await meResponse.Content.ReadAsStringAsync();
        Assert.Multiple(() =>
        {
            Assert.That(meResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), meBody);
            Assert.That(meBody, Does.Contain("\"role\":\"teamMember\""));
            Assert.That(FakeHttpClientFactory.GraphCalls, Is.GreaterThan(0));
        });
    }

    [Test]
    public async Task Rejected_token_never_reaches_the_onboarding_or_graph()
    {
        FakeHttpClientFactory.GraphCalls = 0;
        using var client = Factory().CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        request.Headers.Add("X-Test-Oid", "oid-unlinked-host");
        request.Headers.Add("X-Test-Invalid", "1");
        request.Headers.Add("X-Microsoft-Graph-Token", "graph-token");
        using var response = await client.SendAsync(request);
        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(FakeHttpClientFactory.GraphCalls, Is.Zero);
        });
    }

    [Test]
    public async Task Local_auth_start_and_verify_budgets_are_independent_and_reset_on_success()
    {
        using var client = Factory().CreateClient();
        async Task<HttpStatusCode> PostAsync(string path, object body)
        {
            using var response = await client.PostAsync(path, new StringContent(
                JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));
            return response.StatusCode;
        }

        // Exhaust the start bucket (invalid employee code: 400, still counted).
        for (var request = 0; request < 10; request++)
        {
            Assert.That(await PostAsync("/api/auth/local/start", new { employeeCode = "" }),
                Is.EqualTo(HttpStatusCode.BadRequest));
        }

        Assert.That(await PostAsync("/api/auth/local/start", new { employeeCode = "" }),
            Is.EqualTo(HttpStatusCode.TooManyRequests));
        Assert.That(await PostAsync("/api/auth/local/forgot-password", new { employeeCode = "" }),
            Is.EqualTo(HttpStatusCode.TooManyRequests), "recovery shares the start bucket");
        Assert.That(await PostAsync("/api/auth/local/verify", new { challengeId = "missing", code = "000000" }),
            Is.Not.EqualTo(HttpStatusCode.TooManyRequests), "verify has its own bucket");

        // A successful verification resets both buckets.
        const string challengeId = "host-reset-challenge";
        await using (var connection = await ConnectionAsync())
        {
            await using (var user = new NpgsqlCommand("""
                INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position,
                                    "localAuthEnabled", "passwordHash", "passwordEnrollmentRequired",
                                    "isActive", "updatedAt")
                VALUES (94204, 'Local Reset User', 'local.reset@verify.test', 'teamMember', 'LR-1',
                        'Analyst', true, 'unused', false, true, now())
                ON CONFLICT (id) DO UPDATE SET "localAuthEnabled" = true, "isActive" = true,
                    "passwordEnrollmentRequired" = false, "passwordHash" = 'unused'
                """, connection))
            {
                await user.ExecuteNonQueryAsync();
            }

            await using var challenge = new NpgsqlCommand("""
                INSERT INTO "LocalAuthChallenge" (id, "userId", "otpHash", "expiresAt")
                VALUES ($1, 94204, $2, now() + interval '5 minutes')
                ON CONFLICT (id) DO UPDATE SET "attempts" = 0, "consumedAt" = NULL,
                    "expiresAt" = now() + interval '5 minutes'
                """, connection);
            challenge.Parameters.AddWithValue(challengeId);
            challenge.Parameters.AddWithValue(
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("123456"))).ToLowerInvariant());
            await challenge.ExecuteNonQueryAsync();
        }

        Assert.That(await PostAsync("/api/auth/local/verify", new { challengeId, code = "123456" }),
            Is.EqualTo(HttpStatusCode.OK), "the successful verify issues a session token");
        Assert.That(await PostAsync("/api/auth/local/start", new { employeeCode = "" }),
            Is.EqualTo(HttpStatusCode.BadRequest), "success restored the start budget");
    }

    [Test]
    public async Task Database_constraint_violation_maps_to_a_stable_400_contract()
    {
        using var client = Factory().CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/__test/organization-constraint");
        // The fallback authorization policy still applies to the fixture route.
        request.Headers.Add("X-Test-Oid", "oid-constraint-fixture");
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(document.RootElement.GetProperty("error").GetString(),
                Is.EqualTo("Invalid organization relationship"));
            Assert.That(document.RootElement.GetProperty("code").GetString(),
                Is.EqualTo("invalid_organization_relationship"));
            Assert.That(response.Headers.Contains("X-Request-Id"), Is.True);
        });
    }

    [Test]
    public async Task User_lookup_endpoints_are_organization_scoped()
    {
        await SeedIdentityUserAsync(94202, 94001, "oid-host-a", "Host A", "host.a@verify.test", "teamMember");
        await SeedIdentityUserAsync(94203, 94001, "oid-host-admin", "Host Admin", "host.admin@verify.test", "admin");
        await ExecuteSqlAsync("""
            INSERT INTO "Organization" (id, name, "shortCode", "updatedAt")
            VALUES (94002, 'Host Other Org', 'HO2', now()) ON CONFLICT (id) DO NOTHING
            """);
        await SeedIdentityUserAsync(94250, 94002, "oid-host-b", "Host B", "host.b@verify.test", "teamMember");

        using var client = Factory().CreateClient();
        async Task<HttpResponseMessage> GetAsync(string path, string oid)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("X-Test-Oid", oid);
            return await client.SendAsync(request);
        }

        using var own = await GetAsync("/api/users/94202", "oid-host-a");
        using var otherOrg = await GetAsync("/api/users/94250", "oid-host-a");
        using var adminOther = await GetAsync("/api/users/94250", "oid-host-admin");
        using var orgListA = await GetAsync("/api/users/organizations", "oid-host-a");
        using var orgListAdmin = await GetAsync("/api/users/organizations", "oid-host-admin");
        using var managersOther = await GetAsync("/api/users/managers?organizationId=94002", "oid-host-a");
        using var managersOwn = await GetAsync("/api/users/managers?organizationId=94001", "oid-host-a");

        static async Task<List<long>> OrganizationIdsAsync(HttpResponseMessage response)
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return document.RootElement.EnumerateArray()
                .Select(organization => organization.GetProperty("id").GetInt64())
                .ToList();
        }

        var scopedOrganizations = await OrganizationIdsAsync(orgListA);
        var adminOrganizations = await OrganizationIdsAsync(orgListAdmin);
        Assert.Multiple(() =>
        {
            Assert.That(own.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(otherOrg.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(adminOther.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(scopedOrganizations, Is.EqualTo(new long[] { 94001 }));
            Assert.That(adminOrganizations, Does.Contain(94002));
            Assert.That(managersOther.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(managersOwn.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        });
    }

    private static async Task SeedIdentityUserAsync(
        long id, long organizationId, string subject, string name, string email, string role)
    {
        await using var connection = await ConnectionAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position,
                                "organizationId", "providerSubject", "providerIssuer", "updatedAt")
            VALUES ($1, $2, $3, $4, $5, 'Analyst', $6, $7, 'https://login.test/ghe', now())
            ON CONFLICT (id) DO UPDATE SET
                name = EXCLUDED.name, email = EXCLUDED.email, role = EXCLUDED.role,
                "organizationId" = EXCLUDED."organizationId",
                "providerSubject" = EXCLUDED."providerSubject",
                "providerIssuer" = EXCLUDED."providerIssuer", "updatedAt" = now()
            """, connection);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(name);
        command.Parameters.AddWithValue(email);
        command.Parameters.AddWithValue(role);
        command.Parameters.AddWithValue($"HOST-{id}");
        command.Parameters.AddWithValue(organizationId);
        command.Parameters.AddWithValue(subject);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteSqlAsync(string sql)
    {
        await using var connection = await ConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static WebApplicationFactory<Program> Factory()
    {
        if (_clusterIgnored)
        {
            Assert.Ignore(_ignoreReason);
        }

        return _factory!;
    }

    private static async Task<NpgsqlConnection> ConnectionAsync()
    {
        if (_clusterIgnored)
        {
            Assert.Ignore(_ignoreReason);
        }

        var connection = new NpgsqlConnection(_databaseUrl);
        await connection.OpenAsync();
        return connection;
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
    public async Task DisposeFactoryAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
            _factory = null;
        }
    }

    private sealed class ApiFactory(string databaseUrl) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.UseSetting("environment", "Development");
            builder.UseSetting("DATABASE_URL", databaseUrl);
            builder.UseSetting("LOCAL_AUTH_ENABLED", "true");
            builder.UseSetting("OIDC_AUTHORITY", "https://login.test/ghe");
            builder.UseSetting("OIDC_ISSUER", "https://login.test/ghe");
            builder.UseSetting("OIDC_AUDIENCE", "ghe-test-api-audience");
            builder.UseSetting("OIDC_ALLOWED_CLIENT_IDS", "test-spa-client-id");
            builder.UseSetting("OIDC_REQUIRED_SCOPE", "access_as_user");
            builder.UseSetting("HIS_BASE_URL", "https://his.test/staff");
            builder.UseSetting("HIS_ALLOWED_HOSTS", "his.test");
            builder.UseSetting("STAFF_COMPANY_ORG_MAP", """{"Hollywoodbets Group":"HB"}""");
            // Keep the global limiter well above this fixture's request count.
            builder.UseSetting("RATE_LIMIT_MAX", "100000");

            builder.ConfigureTestServices(services =>
            {
                services.AddAuthentication("Test")
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", _ => { });
                services.AddSingleton<IHttpClientFactory>(new FakeHttpClientFactory());
                // The fixture controller lives in this test assembly: adding
                // the assembly as an MVC application part gives the host a
                // throwaway endpoint inside the real pipeline.
                services.AddControllers()
                    .AddApplicationPart(typeof(ApiHostTests).Assembly);
            });
        }
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers.ContainsKey("X-Test-Invalid"))
            {
                return Task.FromResult(AuthenticateResult.Fail("invalid token"));
            }

            if (!Request.Headers.TryGetValue("X-Test-Oid", out var subject) || string.IsNullOrWhiteSpace(subject))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity(
                [
                    new Claim("oid", subject.ToString()),
                    new Claim("iss", "https://login.test/ghe"),
                    new Claim(ClaimTypes.Name, "Host Test User"),
                ],
                "Test");
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }

    private sealed class FakeHttpClientFactory : IHttpClientFactory
    {
        public static int GraphCalls;

        public HttpClient CreateClient(string name) => new(new FakeHandler(name), disposeHandler: false);
    }

    private sealed class FakeHandler(string clientName) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (clientName == "Graph" || request.RequestUri!.ToString().StartsWith("https://graph.microsoft.com", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref FakeHttpClientFactory.GraphCalls);
                var subject = request.RequestUri!.ToString();
                _ = subject;
                return Task.FromResult(JsonContent(new
                {
                    id = "oid-unlinked-host",
                    employeeId = "HB-11111",
                }));
            }

            return Task.FromResult(JsonContent(new
            {
                success = true,
                data = new[]
                {
                    new
                    {
                        employeeCode = "HB-11111",
                        fullName = "Host Provisioned",
                        email = "host.provisioned@verify.test",
                        departmentName = "Marketing",
                        jobTitle = "Analyst",
                        companyName = "Hollywoodbets Group",
                        branchName = "HOLLYWOODBETS",
                        salaryManagerEmployeeCode = "",
                        managerEmployeeCode = "",
                        employmentStatus = "Active",
                        employmentType = "Permanent",
                        terminationDate = "0001-01-01T00:00:00Z",
                    },
                },
            }));
        }

        private static HttpResponseMessage JsonContent(object body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
    }
}

[ApiController]
[Route("__test")]
public sealed class OrganizationConstraintFixtureController : ControllerBase
{
    /// <summary>Raises the organization constraint inside the real request
    /// pipeline so the middleware mapping is proven end to end.</summary>
    [HttpGet("organization-constraint")]
    public IActionResult ThrowOrganizationConstraint() =>
        throw new PostgresException(
            "test constraint", "ERROR", "ERROR", "23503",
            constraintName: "User_departmentId_organizationId_fkey");
}
