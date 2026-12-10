using System.Text.Json;
using Backend.Contracts;
using Backend.Database;
using Backend.Security;
using Backend.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Tests.Integration;

/// <summary>
/// Adversarial lifecycle contracts against a disposable PostgreSQL database:
/// repeated submit, returned-value escalation, counterparty races, idempotent
/// notification enqueue, markup sanitization, input bounds, pagination clamps,
/// and terminal overrides without workflow evidence. Requires
/// TEST_DATABASE_URL.
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed class AdversarialLifecycleTests
{
    private const string AdversarialDb = "ghe_dotnet_adversarial";
    private const long OrgId = 95501;
    private const long DepartmentId = 95601;
    private const long DeclarerId = 95701;
    private const long ManagerId = 95702;
    private const long HrId = 95703;
    private const long AdminId = 95704;

    private static string? _adversarialUrl;
    private static NpgsqlDataSource? _dataSource;
    private static bool _clusterIgnored;
    private static string _ignoreReason = "TEST_DATABASE_URL not configured; skipping the adversarial fixtures.";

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
                $"DROP DATABASE IF EXISTS \"{AdversarialDb}\" WITH (FORCE)", adminConnection))
            {
                await drop.ExecuteNonQueryAsync();
            }

            await using (var create = new NpgsqlCommand(
                $"CREATE DATABASE \"{AdversarialDb}\"", adminConnection))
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

        _adversarialUrl = ToUrl(WithDatabase(cluster, AdversarialDb));
        _dataSource = NpgsqlDataSource.Create(_adversarialUrl);
        await PostgresMigrationRunner.RunAsync(_dataSource, NullLogger.Instance, CancellationToken.None);

        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var seed = new NpgsqlCommand("""
            INSERT INTO "Organization" (id, name, "shortCode", "updatedAt")
            VALUES (95501, 'Adversarial Org', 'ADV', now());
            INSERT INTO "Department" (id, "organizationId", name, "updatedAt")
            VALUES (95601, 95501, 'Marketing', now());
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position,
                                "organizationId", "departmentId", "managerId", "updatedAt")
            VALUES
                (95701, 'Adversarial Declarer', 'adv.declarer@verify.test', 'teamMember', 'ADV-1', 'Analyst', 95501, 95601, 95702, now()),
                (95702, 'Adversarial Manager', 'adv.manager@verify.test', 'approver', 'ADV-2', 'Line Manager', 95501, 95601, 95703, now()),
                (95703, 'Adversarial HR', 'adv.hr@verify.test', 'approver', 'ADV-3', 'Head of HR', 95501, 95601, NULL, now()),
                (95704, 'Adversarial Admin', 'adv.admin@verify.test', 'admin', 'ADV-4', 'Administrator', 95501, 95601, NULL, now());

            INSERT INTO "SystemConfig" (id, "highValueThreshold", "mediumValueThreshold",
                "slaEscalationDays", "maxDeclarationsPerCounterparty", "maximumValue",
                "emailTemplate", "notificationTemplates")
            VALUES ('default', 1000, 1000, 3, 5, 1000000, 'Adversarial template', '{}')
            ON CONFLICT (id) DO NOTHING;

            INSERT INTO "ApprovalOption" (id, value, label)
            VALUES ('opt-accept', 'accept', 'Approved'),
                   ('opt-return', 'return', 'Returned'),
                   ('opt-decline', 'decline', 'Declined')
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
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            DELETE FROM "Declaration";
            DELETE FROM "EmailOutbox";
            DELETE FROM "AttachmentCleanupOutbox";
            """, connection);
        await command.ExecuteNonQueryAsync();
    }

    [Test]
    public async Task Second_submit_is_rejected_and_keeps_one_workflow()
    {
        var created = await Declarations().CreateAsync(Declarer(), Request(100), CancellationToken.None);
        await Declarations().SubmitAsync(Declarer(), created.Id, CancellationToken.None);

        var error = Assert.ThrowsAsync<DomainException>(() =>
            Declarations().SubmitAsync(Declarer(), created.Id, CancellationToken.None));
        Assert.Multiple(() =>
        {
            Assert.That(error!.ErrorCode, Is.EqualTo("not_submittable"));
            Assert.That(error.StatusCode, Is.EqualTo(400));
        });

        await using var connection = await Source().OpenConnectionAsync();
        await using var steps = new NpgsqlCommand("""
            SELECT COUNT(*) FROM "WorkflowInstanceStep" st
            JOIN "Declaration" d ON d."declarationPk" = st."declarationPk"
            WHERE d.id = $1
            """, connection);
        steps.Parameters.AddWithValue(created.Id);
        var stepRows = (long)(await steps.ExecuteScalarAsync())!;
        await using var submitted = new NpgsqlCommand("""
            SELECT COUNT(*) FROM "DeclarationAuditEvent"
            WHERE "declarationId" = $1 AND action = 'submitted'
            """, connection);
        submitted.Parameters.AddWithValue(created.Id);
        var submittedRows = (long)(await submitted.ExecuteScalarAsync())!;
        Assert.Multiple(() =>
        {
            Assert.That(stepRows, Is.EqualTo(1L));
            Assert.That(submittedRows, Is.EqualTo(1L),
                "a rejected second submit must not record another submission");
        });
    }

    [Test]
    public async Task Returned_declaration_resubmitted_with_higher_value_gains_the_hr_step()
    {
        var created = await Declarations().CreateAsync(Declarer(), Request(100), CancellationToken.None);
        await Declarations().SubmitAsync(Declarer(), created.Id, CancellationToken.None);
        await Workflows().ApproveAsync(
            Manager(), new WorkflowService.ApproveRequest(created.Id, "return", "more detail"),
            CancellationToken.None);

        await Declarations().UpdateAsync(
            Declarer(), created.Id,
            Update(value: 1500, substantiation: "Substantiation for the higher value"),
            CancellationToken.None);
        await Declarations().SubmitAsync(Declarer(), created.Id, CancellationToken.None);

        var roles = await StepRolesAsync(created.Id);
        Assert.That(roles, Does.Contain("hr"),
            "a returned declaration resubmitted above the threshold must gain the HR step");
        Assert.That(await DeclarationStatusAsync(created.Id), Is.EqualTo("Pending"));
    }

    [Test]
    public async Task Concurrent_creates_share_one_counterparty_row()
    {
        var counterparty = $"Adversarial Concurrent Supplies {Guid.NewGuid():N}";
        var outcomes = await Task.WhenAll(
            CaptureAsync(() => Declarations().CreateAsync(Declarer(), Request(100, counterparty), CancellationToken.None)),
            CaptureAsync(() => Declarations().CreateAsync(Declarer(), Request(100, counterparty), CancellationToken.None)));

        Assert.That(outcomes.Count(outcome => outcome is not null), Is.EqualTo(2),
            $"both creates must succeed: {string.Join(",", outcomes.Select(o => o?.ErrorCode ?? "ok"))}");
        await using var connection = await Source().OpenConnectionAsync();
        await using var count = new NpgsqlCommand(
            """SELECT COUNT(*) FROM "Counterparty" WHERE name = $1""", connection);
        count.Parameters.AddWithValue(counterparty);
        Assert.That(await count.ExecuteScalarAsync(), Is.EqualTo(1L),
            "the unique constraint path must resolve to one counterparty row");
    }

    [Test]
    public async Task Email_dedupe_key_prevents_duplicate_outbox_rows()
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var call = new NpgsqlCommand(
                "CALL public.enqueue_email_notification($1, $2, $3, $4, $5, $6)", connection, transaction);
            call.Parameters.AddWithValue("managerApproval");
            call.Parameters.AddWithValue("GHE-TEST-0001");
            call.Parameters.AddWithValue("dedupe@example.test");
            call.Parameters.AddWithValue("subject");
            call.Parameters.AddWithValue("body");
            call.Parameters.AddWithValue("dedupe-key-1");
            await call.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        await using var count = new NpgsqlCommand(
            """SELECT COUNT(*) FROM "EmailOutbox" WHERE "dedupeKey" = 'dedupe-key-1'""", connection);
        Assert.That(await count.ExecuteScalarAsync(), Is.EqualTo(1L));
    }

    [Test]
    public async Task Create_sanitizes_markup_in_user_content()
    {
        var created = await Declarations().CreateAsync(
            Declarer(),
            Request(100, counterparty: "<b>Evil</b> Supplier", description: "<script>alert(1)</script>Hello <img src=x onerror=alert(2)>"),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(created.Counterparty, Does.Not.Contain("<"));
            Assert.That(created.Description, Does.Not.Contain("<script>"));
            Assert.That(created.Description, Does.Contain("alert(1)Hello"));
        });
    }

    [Test]
    public async Task Create_rejects_overlong_description_negative_value_and_unknown_type()
    {
        var overlong = Assert.ThrowsAsync<DomainException>(() =>
            Declarations().CreateAsync(Declarer(), Request(100, description: new string('x', 10_001)), CancellationToken.None));
        var negative = Assert.ThrowsAsync<DomainException>(() =>
            Declarations().CreateAsync(Declarer(), Request(-5), CancellationToken.None));
        var unknownType = Assert.ThrowsAsync<DomainException>(() =>
            Declarations().CreateAsync(Declarer(), Request(100, type: "Bribe"), CancellationToken.None));
        Assert.Multiple(() =>
        {
            Assert.That(overlong!.ErrorCode, Is.EqualTo("invalid_request"));
            Assert.That(negative!.ErrorCode, Is.EqualTo("invalid_request"));
            Assert.That(unknownType!.ErrorCode, Is.EqualTo("invalid_request"));
        });
    }

    [Test]
    public async Task List_clamps_pagination_bounds()
    {
        await Declarations().CreateAsync(Declarer(), Request(100), CancellationToken.None);

        var hugeLimit = await Declarations().ListAsync(Admin(), null, null, 1000, 0, CancellationToken.None);
        var negativeOffset = await Declarations().ListAsync(Admin(), null, null, 10, -5, CancellationToken.None);
        var hostileSearch = await Declarations().ListAsync(Admin(), null, "%_' OR 1=1 --", 10, 0, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(hugeLimit, Has.Count.LessThanOrEqualTo(100));
            Assert.That(negativeOffset, Has.Count.EqualTo(1));
            Assert.That(hostileSearch, Is.Not.Null, "search text is a bound parameter, never SQL");
        });
    }

    [Test]
    public async Task Counterparty_contact_name_is_bounded()
    {
        // A unique counterparty guarantees the create path (not a pre-existing
        // row) writes the contact name.
        var created = await Declarations().CreateAsync(
            Declarer(),
            Request(100, counterparty: $"Adversarial Contact {Guid.NewGuid():N}", contactPerson: new string('c', 300)),
            CancellationToken.None);
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """SELECT length("contactName") FROM "Counterparty" WHERE name = $1""", connection);
        command.Parameters.AddWithValue(created.Counterparty);
        Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(200L));
    }

    [Test]
    public async Task Terminal_override_requires_a_workflow_instance()
    {
        var created = await Declarations().CreateAsync(Declarer(), Request(100), CancellationToken.None);
        var error = Assert.ThrowsAsync<DomainException>(() =>
            Declarations().OverrideStatusAsync(Admin(), created.Id, "Approved", CancellationToken.None));
        Assert.That(error!.ErrorCode, Is.EqualTo("terminal_without_workflow"));
    }

    // ---------- Helpers ----------

    private static DeclarationService Declarations()
    {
        var dataSource = Source();
        return new DeclarationService(
            dataSource, new WorkflowService(dataSource),
            new NotificationService(new EnvConfiguration()));
    }

    private static WorkflowService Workflows() => new(Source());

    private static CurrentUser User(long id, string role, string? position = null) => new()
    {
        Id = id,
        Name = $"User {id}",
        Email = $"user{id}@verify.test",
        Role = role,
        IsActive = true,
        IsAdmin = role == "admin",
        OrganizationId = OrgId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Department = "Marketing",
        Position = position,
    };

    private static CurrentUser Declarer() => User(DeclarerId, "teamMember", "Analyst");
    private static CurrentUser Manager() => User(ManagerId, "approver", "Line Manager");
    private static CurrentUser Admin() => User(AdminId, "admin");

    private static CreateDeclarationRequest Request(
        decimal value = 100, string counterparty = "Adversarial Supplier",
        string type = "Gift", string description = "Adversarial fixture declaration",
        string contactPerson = "Contact") => new(
        Employee: "Adversarial Declarer",
        EmployeeId: DeclarerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        TeamMemberNumber: "ADV-1",
        LineManager: "Adversarial Manager",
        Position: "Analyst",
        Department: "Marketing",
        Company: "Adversarial Org",
        Team: null,
        Type: type,
        Counterparty: counterparty,
        Value: value,
        Submitted: "2026-12-01",
        Approver: "Adversarial Manager",
        ApproverId: ManagerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Priority: "Low",
        Description: description,
        Relationship: "Supplier",
        ReceivedGiven: "Received",
        From: "Supplier",
        ContactPerson: contactPerson,
        BiddingProcess: "No",
        ContractNegotiation: null,
        Occasion: "Festive",
        Date: "2026-11-30",
        Instances: "1",
        PublicOfficial: "No",
        Substantiation: value >= 1000 ? "Substantiation" : null,
        OrganizationId: OrgId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static UpdateDeclarationRequest Update(decimal? value = null, string? substantiation = null) => new(
        Value: value is null ? null : JsonDocument.Parse(value.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)).RootElement,
        Type: null, Counterparty: null, Submitted: null, ApproverId: null, Priority: null,
        Description: null, Relationship: null, ReceivedGiven: null, From: null,
        ContactPerson: null, BiddingProcess: null, ContractNegotiation: null, Occasion: null,
        Date: null, Instances: null, PublicOfficial: null, Substantiation: substantiation,
        OrganizationId: null, LineManager: null);

    private static async Task<DomainException?> CaptureAsync(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (DomainException failure)
        {
            return failure;
        }
    }

    private static async Task<List<string>> StepRolesAsync(string declarationId)
    {
        var roles = new List<string>();
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            SELECT st.role FROM "WorkflowInstanceStep" st
            JOIN "Declaration" d ON d."declarationPk" = st."declarationPk"
            WHERE d.id = $1 ORDER BY st."stepOrder"
            """, connection);
        command.Parameters.AddWithValue(declarationId);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            roles.Add(reader.GetString(0));
        }

        return roles;
    }

    private static async Task<string> DeclarationStatusAsync(string declarationId)
    {
        await using var connection = await Source().OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """SELECT status FROM "Declaration" WHERE id = $1""", connection);
        command.Parameters.AddWithValue(declarationId);
        return (string)(await command.ExecuteScalarAsync())!;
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
}
