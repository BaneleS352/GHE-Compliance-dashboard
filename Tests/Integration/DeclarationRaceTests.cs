using Backend.Contracts;
using Backend.Database;
using Backend.Security;
using Backend.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Tests.Integration;

/// <summary>
/// PostgreSQL-backed race fixtures (Phase 5/6 exit-gate requirements,
/// ported from `phase3-evidence-races.test.ts` and the source-traced
/// rule-edit/submit race):
/// - lifecycle edits serialize against concurrent mutations (stale 409);
/// - concurrent approval claims produce exactly one decision;
/// - a concurrent rule edit and submission always persist ONE complete rule
///   version (FOR SHARE / FOR UPDATE lock order, never a mixed snapshot);
/// - concurrent last-admin removals serialize to a single winner.
/// Requires TEST_DATABASE_URL (a cluster URL with CREATEDB rights); the
/// fixture deploys the frozen migration stream into a disposable database.
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed class DeclarationRaceTests
{
    private const string RaceDb = "ghe_dotnet_race";
    private const long OrgId = 9001;
    private const long AdminOneId = 9101;
    private const long LineManagerId = 9102;
    private const long DeclarerId = 9103;
    private const long HrApproverId = 9104;
    private const long AdminTwoId = 9151;

    private static string? _raceUrl;
    private static NpgsqlDataSource? _dataSource;
    private static bool _clusterIgnored;
    private static string _ignoreReason = "TEST_DATABASE_URL not configured; skipping the race fixtures.";

    [OneTimeSetUp]
    public async Task DeploySchemaAndSeedAsync()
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
                $"DROP DATABASE IF EXISTS \"{RaceDb}\" WITH (FORCE)", adminConnection))
            {
                await drop.ExecuteNonQueryAsync();
            }

            await using (var create = new NpgsqlCommand(
                $"CREATE DATABASE \"{RaceDb}\"", adminConnection))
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

        _raceUrl = ToUrl(WithDatabase(cluster, RaceDb));
        _dataSource = NpgsqlDataSource.Create(_raceUrl);

        // Deploy the frozen migration stream into the disposable database.
        await PostgresMigrationRunner.RunAsync(_dataSource, NullLogger.Instance, CancellationToken.None);
        await SeedAsync(_dataSource);
    }

    private static async Task SeedAsync(NpgsqlDataSource dataSource)
    {
        const string seedSql = """
            INSERT INTO "Organization" (id, name, "shortCode", "updatedAt")
            VALUES (9001, 'Verify Org', 'VO', now()) ON CONFLICT (id) DO NOTHING;

            INSERT INTO "Department" (id, "organizationId", name, "updatedAt")
            VALUES (9201, 9001, 'Marketing', now()), (9202, 9001, 'HR', now())
            ON CONFLICT (id) DO NOTHING;

            INSERT INTO "User" (id, name, email, role, "isActive", "teamMemberNumber",
                                position, "organizationId", "departmentId", "managerId", "updatedAt")
            VALUES
                (9101, 'Admin One', 'admin9001@verify.test', 'admin', true, 'A-9001', 'Administrator', 9001, 9201, NULL, now()),
                (9102, 'Line Manager', 'lm9001@verify.test', 'approver', true, 'A-9002', 'Line Manager', 9001, 9201, NULL, now()),
                (9103, 'Team Member', 'tm9001@verify.test', 'teamMember', true, 'T-9003', 'Analyst', 9001, 9201, 9102, now()),
                (9104, 'HR Approver', 'hr9001@verify.test', 'approver', true, 'A-9004', 'HR Officer', 9001, 9202, NULL, now()),
                (9151, 'Admin Two', 'admin9151@verify.test', 'admin', true, 'A-9151', 'Administrator', 9001, 9201, NULL, now())
            ON CONFLICT (id) DO NOTHING;

            INSERT INTO "SystemConfig" (id, "highValueThreshold", "mediumValueThreshold",
                "slaEscalationDays", "maxDeclarationsPerCounterparty", "maximumValue",
                "emailTemplate", "notificationTemplates")
            VALUES ('default', 1000, 500, 3, 5, 1000000, 'Verify template', '{}')
            ON CONFLICT (id) DO NOTHING;

            INSERT INTO "ApprovalOption" (id, value, label)
            VALUES ('opt-accept', 'accept', 'Approved'),
                   ('opt-decline', 'decline', 'Declined'),
                   ('opt-return', 'return', 'Returned')
            ON CONFLICT (id) DO NOTHING;

            INSERT INTO "WorkflowRule" (id, name, condition, priority, "updatedAt")
            VALUES (1, 'Standard approval', 'gift', 1, now()), (2, 'High value approval', 'gift', 2, now())
            ON CONFLICT (id) DO NOTHING;

            INSERT INTO "WorkflowRuleStep" ("ruleId", "order", role, label)
            VALUES (1, 1, 'lineManager', 'Manager approval'),
                   (2, 1, 'lineManager', 'Manager approval'),
                   (2, 2, 'hr', 'HR approval')
            ON CONFLICT ("ruleId", "order") DO NOTHING;
            """;

        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(seedSql, connection);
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

    private static CurrentUser User(long id, string role, string? department = null, string? position = null) => new()
    {
        Id = id,
        Name = $"User {id}",
        Email = $"user{id}@verify.test",
        Role = role,
        IsActive = true,
        IsAdmin = role == "admin",
        OrganizationId = OrgId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Department = department,
        Position = position,
    };

    private static CurrentUser Declarer() => User(DeclarerId, "teamMember", department: "Marketing", position: "Analyst");
    private static CurrentUser LineManager() => User(LineManagerId, "approver", department: "Marketing", position: "Line Manager");
    private static CurrentUser Admin() => User(AdminOneId, "admin");

    private static (DeclarationService Declarations, WorkflowService Workflows, WorkflowRuleService Rules, AdminUserService AdminUsers) BuildServices()
    {
        var dataSource = Source();
        var workflow = new WorkflowService(dataSource);
        var notifications = new NotificationService(new EnvConfiguration());
        var declarations = new DeclarationService(dataSource, workflow, notifications);
        var rules = new WorkflowRuleService(dataSource);
        var adminUsers = new AdminUserService(dataSource, new StaticConfiguration());
        return (declarations, workflow, rules, adminUsers);
    }

    private static CreateDeclarationRequest DraftRequest(decimal value) => new(
        Employee: "Team Member",
        EmployeeId: DeclarerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        TeamMemberNumber: "T-9003",
        LineManager: "Line Manager",
        Position: "Analyst",
        Department: "Marketing",
        Company: null,
        Team: null,
        Type: "Gift",
        Counterparty: "Race Supplier",
        Value: value,
        Submitted: "2026-12-01",
        Approver: null,
        ApproverId: null,
        Priority: "Low",
        Description: "Race fixture declaration",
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
        Substantiation: null,
        OrganizationId: OrgId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private async Task<(string PublicId, long Pk)> CreateDraftAsync(decimal value)
    {
        var (declarations, _, _, _) = BuildServices();
        var created = await declarations.CreateAsync(Declarer(), DraftRequest(value), CancellationToken.None);
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT \"declarationPk\" FROM \"Declaration\" WHERE id = $1", connection);
        command.Parameters.AddWithValue(created.Id);
        var pk = (long)(await command.ExecuteScalarAsync())!;
        return (created.Id, pk);
    }

    private async Task<(string PublicId, long Pk)> CreateAndSubmitAsync(decimal value)
    {
        var (publicId, pk) = await CreateDraftAsync(value);
        var (declarations, _, _, _) = BuildServices();
        await declarations.SubmitAsync(Declarer(), publicId, CancellationToken.None);
        return (publicId, pk);
    }

    /// <summary>Blocks until at least `expected` other backends are waiting on
    /// a lock, guaranteeing the racing tasks actually overlap.</summary>
    private static async Task WaitForLockContentionAsync(
        NpgsqlDataSource dataSource, int expectedWaiters, int timeoutSeconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            await using var connection = await dataSource.OpenConnectionAsync();
            await using var command = new NpgsqlCommand(
                """
                SELECT COUNT(*) FROM pg_catalog.pg_stat_activity
                WHERE datname = current_database()
                  AND pid <> pg_backend_pid()
                  AND wait_event_type = 'Lock'
                """, connection);
            var waiting = (long)(await command.ExecuteScalarAsync())!;
            if (waiting >= expectedWaiters)
            {
                return;
            }

            await Task.Delay(50);
        }
    }

    // ---------- Race 1: edit vs concurrent updatedAt mutation ----------

    [Test]
    public async Task Edit_serializes_against_concurrent_mutation_with_stale_409()
    {
        var (publicId, pk) = await CreateDraftAsync(250m);
        var (declarations, _, _, _) = BuildServices();
        var dataSource = Source();

        var blocker = await dataSource.OpenConnectionAsync();
        await using var __ = blocker;
        await using var transaction = await blocker.BeginTransactionAsync();
        await using (var lockRow = new NpgsqlCommand(
            "SELECT \"declarationPk\" FROM \"Declaration\" WHERE \"declarationPk\" = $1 FOR UPDATE",
            blocker, transaction))
        {
            lockRow.Parameters.AddWithValue(pk);
            await lockRow.ExecuteScalarAsync();
        }

        await using (var bump = new NpgsqlCommand(
            "UPDATE \"Declaration\" SET \"updatedAt\" = now() WHERE \"declarationPk\" = $1",
            blocker, transaction))
        {
            bump.Parameters.AddWithValue(pk);
            await bump.ExecuteNonQueryAsync();
        }

        var editTask = Task.Run(async () =>
        {
            try
            {
                await declarations.UpdateAsync(
                    Declarer(),
                    publicId,
                    new UpdateDeclarationRequest(
                        Value: System.Text.Json.JsonDocument.Parse("300").RootElement,
                        Type: null, Counterparty: null, Submitted: null, ApproverId: null,
                        Priority: "low", Description: "edited", Relationship: null,
                        ReceivedGiven: null, From: null, ContactPerson: null,
                        BiddingProcess: null, ContractNegotiation: null, Occasion: null,
                        Date: null, Instances: null, PublicOfficial: null,
                        Substantiation: null, OrganizationId: null, LineManager: null),
                    CancellationToken.None);
                return (DomainException?)null;
            }
            catch (DomainException failure)
            {
                return failure;
            }
        });

        // Deterministic overlap: wait until the edit is blocked on the row lock.
        await WaitForLockContentionAsync(dataSource, 1);
        await transaction.CommitAsync();

        var failure = await editTask;
        Assert.That(failure, Is.Not.Null, "the concurrent edit must lose the stale-write check");
        Assert.That(failure!.StatusCode, Is.EqualTo(409));
        Assert.That(failure.ErrorCode, Is.EqualTo("stale_write"));

        // The loser must not have applied anything.
        await using var verify = await dataSource.OpenConnectionAsync();
        await using var check = new NpgsqlCommand(
            "SELECT COUNT(*) FROM \"DeclarationDetail\" WHERE \"declarationPk\" = $1 AND description = 'edited'",
            verify);
        check.Parameters.AddWithValue(pk);
        Assert.That(await check.ExecuteScalarAsync(), Is.EqualTo(0L));
    }

    // ---------- Race 1b: double submission ----------

    [Test]
    public async Task Concurrent_submits_have_exactly_one_winner()
    {
        var (publicId, pk) = await CreateDraftAsync(250m);
        var (declarations, _, _, _) = BuildServices();
        var dataSource = Source();

        // Hold the declaration row so both submissions reach the lock.
        var blocker = await dataSource.OpenConnectionAsync();
        await using var __ = blocker;
        await using var transaction = await blocker.BeginTransactionAsync();
        await using (var lockRow = new NpgsqlCommand(
            "SELECT \"declarationPk\" FROM \"Declaration\" WHERE \"declarationPk\" = $1 FOR UPDATE",
            blocker, transaction))
        {
            lockRow.Parameters.AddWithValue(pk);
            await lockRow.ExecuteScalarAsync();
        }

        static async Task<DomainException?> SubmitAsync(DeclarationService service, string id)
        {
            try
            {
                await service.SubmitAsync(Declarer(), id, CancellationToken.None);
                return null;
            }
            catch (DomainException failure)
            {
                return failure;
            }
        }

        var first = Task.Run(() => SubmitAsync(declarations, publicId));
        var second = Task.Run(() => SubmitAsync(declarations, publicId));
        await WaitForLockContentionAsync(dataSource, 2);
        await transaction.CommitAsync();

        var failures = await Task.WhenAll(first, second);
        Assert.Multiple(() =>
        {
            Assert.That(failures.Count(failure => failure is null), Is.EqualTo(1),
                "exactly one submission may win");
            Assert.That(
                failures.Single(failure => failure is not null)!.ErrorCode,
                Is.AnyOf("not_submittable", "stale_write"));
        });

        await using var connection = await dataSource.OpenConnectionAsync();
        await using (var steps = new NpgsqlCommand(
            """SELECT COUNT(*) FROM "WorkflowInstanceStep" WHERE "declarationPk" = $1""", connection))
        {
            steps.Parameters.AddWithValue(pk);
            Assert.That(await steps.ExecuteScalarAsync(), Is.EqualTo(1L),
                "a rejected double submission must not create a second step set");
        }

        await using (var submitted = new NpgsqlCommand(
            """
            SELECT COUNT(*) FROM "DeclarationAuditEvent"
            WHERE "declarationPk" = $1 AND action = 'submitted'
            """, connection))
        {
            submitted.Parameters.AddWithValue(pk);
            Assert.That(await submitted.ExecuteScalarAsync(), Is.EqualTo(1L));
        }
    }

    // ---------- Race 2: concurrent approval claims ----------

    [Test]
    public async Task Concurrent_approval_claims_produce_exactly_one_decision()
    {
        var (publicId, pk) = await CreateAndSubmitAsync(250m);
        var (_, workflows, _, _) = BuildServices();
        var dataSource = Source();

        var approver = LineManager();
        var first = Task.Run(async () =>
        {
            try
            {
                await workflows.ApproveAsync(
                    approver,
                    new WorkflowService.ApproveRequest(publicId, "accept", "first claim"),
                    CancellationToken.None);
                return (DomainException?)null;
            }
            catch (DomainException failure)
            {
                return failure;
            }
        });
        var second = Task.Run(async () =>
        {
            try
            {
                await workflows.ApproveAsync(
                    approver,
                    new WorkflowService.ApproveRequest(publicId, "accept", "second claim"),
                    CancellationToken.None);
                return (DomainException?)null;
            }
            catch (DomainException failure)
            {
                return failure;
            }
        });

        var failures = await Task.WhenAll(first, second);
        var succeeded = failures.Count(failure => failure is null);
        var rejected = failures.Where(failure => failure is not null).ToList();

        Assert.That(succeeded, Is.EqualTo(1), "exactly one claim may win");
        Assert.That(rejected, Has.Count.EqualTo(1));
        Assert.That(
            rejected[0]!.StatusCode,
            Is.AnyOf(403, 409),
            "the loser is denied by assignment recheck (403) or claim loss (409)");

        // Exactly one decided workflow step and one decision audit event.
        await using var connection = await dataSource.OpenConnectionAsync();
        await using (var decided = new NpgsqlCommand(
            """
            SELECT COUNT(*) FROM "WorkflowInstanceStep"
            WHERE "declarationPk" = $1 AND status = 'approved'
            """, connection))
        {
            decided.Parameters.AddWithValue(pk);
            Assert.That(await decided.ExecuteScalarAsync(), Is.EqualTo(1L));
        }

        await using (var audit = new NpgsqlCommand(
            """
            SELECT COUNT(*) FROM "DeclarationAuditEvent"
            WHERE "declarationPk" = $1 AND action = 'workflow_decision'
            """, connection))
        {
            audit.Parameters.AddWithValue(pk);
            Assert.That(await audit.ExecuteScalarAsync(), Is.EqualTo(1L),
                "the claim mechanism must prevent a duplicate decision");
        }

        await using (var status = new NpgsqlCommand(
            "SELECT status FROM \"Declaration\" WHERE \"declarationPk\" = $1", connection))
        {
            status.Parameters.AddWithValue(pk);
            Assert.That(await status.ExecuteScalarAsync(), Is.EqualTo("Approved"));
        }
    }

    // ---------- Race 3: submission vs concurrent rule edit (Phase 6) ----------

    [Test]
    public async Task Submit_persists_one_complete_rule_version_against_concurrent_edit()
    {
        var (publicId, pk) = await CreateDraftAsync(250m);
        var (declarations, _, rules, _) = BuildServices();
        var dataSource = Source();

        // Hold the rule row so both the submission (FOR SHARE) and the rule
        // edit (FOR UPDATE) are queued before either proceeds.
        var holder = await dataSource.OpenConnectionAsync();
        await using var __ = holder;
        await using var holdTransaction = await holder.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand(
            "SELECT id FROM \"WorkflowRule\" WHERE id = 1 FOR UPDATE", holder, holdTransaction))
        {
            await hold.ExecuteScalarAsync();
        }

        var oldVersion = new List<(int Order, string Role, string Label)>
        {
            (1, "lineManager", "Manager approval"),
        };
        var newVersion = new List<(int Order, string Role, string Label)>
        {
            (1, "lineManager", "Manager approval v2"),
            (2, "hr", "HR approval v2"),
        };

        var submitTask = Task.Run(async () =>
        {
            await declarations.SubmitAsync(Declarer(), publicId, CancellationToken.None);
            return (Exception?)null;
        });
        var editTask = Task.Run(async () =>
        {
            try
            {
                await rules.UpdateRuleAsync(
                    1,
                    new UpdateWorkflowRuleRequest(null, null, null,
                    [
                        new WorkflowRuleStepDto(1, "lineManager", "Manager approval v2"),
                        new WorkflowRuleStepDto(2, "hr", "HR approval v2"),
                    ]),
                    CancellationToken.None);
                return (Exception?)null;
            }
            catch (Exception failure)
            {
                return failure;
            }
        });

        // Deterministic overlap: both tasks must be waiting on the rule row.
        await WaitForLockContentionAsync(dataSource, 2);
        await holdTransaction.CommitAsync();

        var submitFailure = await submitTask;
        var editFailure = await editTask;

        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(submitFailure, Is.Null, "submission must succeed under either rule version");
                Assert.That(editFailure, Is.Null, "rule edit must succeed under either order");
            });

            // The persisted instance must match ONE complete version exactly.
            await using var connection = await dataSource.OpenConnectionAsync();
            await using var steps = new NpgsqlCommand(
                """
                SELECT s."stepOrder", s.role, s.label
                FROM "WorkflowInstanceStep" s
                WHERE s."declarationPk" = $1
                ORDER BY s."stepOrder"
                """, connection);
            steps.Parameters.AddWithValue(pk);
            var persisted = new List<(int Order, string Role, string Label)>();
            await using (var reader = await steps.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    persisted.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
                }
            }

            var matchesOld = persisted.SequenceEqual(oldVersion);
            var matchesNew = persisted.SequenceEqual(newVersion);
            Assert.That(
                matchesOld || matchesNew,
                Is.True,
                $"persisted steps must be one complete rule version, saw [{string.Join(", ", persisted)}]");

            // The producing rule is recorded and the declaration is Pending.
            await using (var instance = new NpgsqlCommand(
                "SELECT \"ruleId\" FROM \"WorkflowInstance\" WHERE \"declarationPk\" = $1", connection))
            {
                instance.Parameters.AddWithValue(pk);
                Assert.That(await instance.ExecuteScalarAsync(), Is.EqualTo(1L));
            }

            await using (var status = new NpgsqlCommand(
                "SELECT status FROM \"Declaration\" WHERE \"declarationPk\" = $1", connection))
            {
                status.Parameters.AddWithValue(pk);
                Assert.That(await status.ExecuteScalarAsync(), Is.EqualTo("Pending"));
            }
        }
        finally
        {
            // Restore the canonical rule 1 for other fixtures in the session.
            await using var restore = await dataSource.OpenConnectionAsync();
            await using (var relabel = new NpgsqlCommand(
                "UPDATE \"WorkflowRuleStep\" SET label = 'Manager approval' WHERE \"ruleId\" = 1 AND \"order\" = 1", restore))
            {
                await relabel.ExecuteNonQueryAsync();
            }

            await using (var removeHr = new NpgsqlCommand(
                "DELETE FROM \"WorkflowRuleStep\" WHERE \"ruleId\" = 1 AND \"order\" = 2", restore))
            {
                await removeHr.ExecuteNonQueryAsync();
            }
        }
    }

    // ---------- Race 4: concurrent last-admin removal ----------

    [Test]
    public async Task Concurrent_last_admin_removals_serialize_to_one_winner()
    {
        var (_, _, _, adminUsers) = BuildServices();
        var dataSource = Source();

        var demoteOne = Task.Run(async () =>
        {
            try
            {
                await adminUsers.UpdateUserAsync(
                    AdminOneId,
                    new UpdateUserRequest(null, null, "teamMember", null, null, null, null, null, null),
                    CancellationToken.None);
                return (DomainException?)null;
            }
            catch (DomainException failure)
            {
                return failure;
            }
        });
        var demoteTwo = Task.Run(async () =>
        {
            try
            {
                await adminUsers.UpdateUserAsync(
                    AdminTwoId,
                    new UpdateUserRequest(null, null, "teamMember", null, null, null, null, null, null),
                    CancellationToken.None);
                return (DomainException?)null;
            }
            catch (DomainException failure)
            {
                return failure;
            }
        });

        // Both lock the admin set in stable id order; the second observes the
        // first commit and must refuse to remove the last active admin.
        var failures = await Task.WhenAll(demoteOne, demoteTwo);
        var succeeded = failures.Count(failure => failure is null);
        var rejected = failures.Where(failure => failure is not null).ToList();

        Assert.That(succeeded, Is.EqualTo(1), "exactly one demotion may remove the second-to-last admin");
        Assert.That(rejected, Has.Count.EqualTo(1));
        Assert.That(rejected[0]!.StatusCode, Is.EqualTo(400));
        Assert.That(rejected[0]!.ErrorCode, Is.EqualTo("last_admin"));

        // Exactly one active admin remains.
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var activeAdmins = new NpgsqlCommand(
            "SELECT COUNT(*) FROM \"User\" WHERE role = 'admin' AND \"isActive\" = true", connection);
        Assert.That(await activeAdmins.ExecuteScalarAsync(), Is.EqualTo(1L));
    }

    private static NpgsqlConnectionStringBuilder WithDatabase(NpgsqlConnectionStringBuilder source, string database) =>
        new NpgsqlConnectionStringBuilder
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

    private sealed class StaticConfiguration : Microsoft.Extensions.Configuration.IConfiguration
    {
        private readonly Microsoft.Extensions.Primitives.CancellationChangeToken _reloadToken = new(new CancellationToken(canceled: true));

        public string? this[string key]
        {
            get => key == "OIDC_ISSUER" ? "https://login.test/ghe" : null;
            set => throw new NotSupportedException();
        }

        public Microsoft.Extensions.Primitives.IChangeToken GetReloadToken() => _reloadToken;

        public IEnumerable<Microsoft.Extensions.Configuration.IConfigurationSection> GetChildren() => [];

        public Microsoft.Extensions.Configuration.IConfigurationSection GetSection(string key) =>
            throw new NotSupportedException();
    }
}
// RACE-NUDGE-1
// RACE-NUDGE-2
// RACE-NUDGE-3
// RACE-NUDGE-4
// RACE-NUDGE-5
// RACE-NUDGE-6
// RACE-NUDGE-7
// RACE-NUDGE-8
// RACE-NUDGE-9
// RACE-NUDGE-10
