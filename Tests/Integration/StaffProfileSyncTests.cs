using System.Net;
using System.Text;
using Backend.Database;
using Backend.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Tests.Integration;

/// <summary>
/// Graph/HIS sign-in synchronization contract (backend architecture audit,
/// Phase 4): a matching record applies only HIS-owned fields, identity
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
            DELETE FROM "User" WHERE id IN (97201, 97202, 97203);
            DELETE FROM "Department" WHERE id = 97101;
            DELETE FROM "Organization" WHERE id = 97001;

            INSERT INTO "Organization" (id, name, "shortCode", "updatedAt")
            VALUES (97001, 'Sync Org', 'HB', now());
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
        var service = Service(StaffResponse(EmployeeCode: "HB-204478", ManagerCode: "HB-10001"));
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
    public async Task Graph_object_mismatch_blocks_without_changes()
    {
        var service = Service(StaffResponse(EmployeeCode: "HB-204478"));
        var error = Assert.ThrowsAsync<DomainException>(() =>
            service.SyncAsync(LocalUserId, "different-object-id", "graph-token", CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(403));
        Assert.That((await ReadProfileAsync(LocalUserId)).Position, Is.EqualTo("Junior Analyst"));
    }

    [Test]
    public async Task His_employee_code_mismatch_blocks_without_changes()
    {
        var service = Service(StaffResponse(EmployeeCode: "HB-999999"));
        var error = Assert.ThrowsAsync<DomainException>(() =>
            service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(403));
        Assert.That((await ReadProfileAsync(LocalUserId)).Position, Is.EqualTo("Junior Analyst"));
    }

    [Test]
    public async Task Missing_his_record_is_optional_and_preserves_the_profile()
    {
        var service = Service(StaffResponse(EmployeeCode: null));
        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);
        var profile = await ReadProfileAsync(LocalUserId);
        Assert.Multiple(() =>
        {
            Assert.That(profile.Position, Is.EqualTo("Junior Analyst"));
            Assert.That(profile.SyncedAt, Is.Null);
        });
    }

    [Test]
    public async Task Unavailable_his_is_optional_and_preserves_the_profile()
    {
        var service = Service(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        await service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None);
        var profile = await ReadProfileAsync(LocalUserId);
        Assert.That(profile.Position, Is.EqualTo("Junior Analyst"));
    }

    [Test]
    public async Task Email_owned_by_another_account_blocks()
    {
        await ExecuteAsync("""
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position, "updatedAt")
            VALUES (97203, 'Other Owner', 'taken@verify.test', 'teamMember', 'OO-3', 'Analyst', now())
            """);
        var service = Service(StaffResponse(EmployeeCode: "HB-204478", Email: "taken@verify.test"));
        var error = Assert.ThrowsAsync<DomainException>(() =>
            service.SyncAsync(LocalUserId, ObjectId, "graph-token", CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(403));
    }

    private static StaffProfileSyncService Service(HttpResponseMessage hisResponse)
    {
        var handler = new RoutingHandler(hisResponse);
        return new StaffProfileSyncService(
            new FakeHttpClientFactory(handler),
            Source(),
            new StaticConfiguration(new Dictionary<string, string?>
            {
                ["STAFF_PROFILE_SYNC_ENABLED"] = "true",
                ["HIS_BASE_URL"] = "https://his.test/staff",
                ["HIS_ALLOWED_HOSTS"] = "his.test",
                ["HIS_TOKEN"] = "test-his-token",
                ["STAFF_BRANCH_ORG_MAP"] = """{"HOLLYWOODBETS":"HB"}""",
                ["OIDC_ISSUER"] = "https://login.test/ghe",
            }));
    }

    private static HttpResponseMessage StaffResponse(
        string? EmployeeCode, string ManagerCode = "", string Email = "nomvula@hb.co.za")
    {
        if (EmployeeCode is null)
        {
            return Json(new { success = false, data = Array.Empty<object>() });
        }

        return Json(new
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
                    branchName = "HOLLYWOODBETS",
                    managerEmployeeCode = ManagerCode,
                    employmentStatus = "Active",
                    employmentType = "Permanent",
                    terminationDate = "0001-01-01T00:00:00Z",
                },
            },
        });
    }

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
    };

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

    private sealed class RoutingHandler(HttpResponseMessage hisResponse) : HttpMessageHandler
    {
        private byte[]? _hisBody;
        private string? _hisContentType;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            if (url.StartsWith("https://graph.microsoft.com/v1.0/me", StringComparison.Ordinal))
            {
                return Json(new { id = ObjectId, employeeId = "HB-204478" });
            }

            if (url.StartsWith("https://his.test/staff", StringComparison.Ordinal))
            {
                // Each request gets a fresh response: the service may query the
                // alternate parameter name after a no-match.
                _hisBody ??= await hisResponse.Content.ReadAsByteArrayAsync(cancellationToken);
                _hisContentType ??= hisResponse.Content.Headers.ContentType?.ToString() ?? "application/json";
                return new HttpResponseMessage(hisResponse.StatusCode)
                {
                    Content = new ByteArrayContent(_hisBody) { Headers = { ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(_hisContentType) } },
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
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
}
