using Tests.Support;
using Backend.Services;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Tests.Integration;

/// <summary>
/// Transactional notification enqueue: one outbox row per dedupe key, rendered
/// template content, disabled delivery, and savepoint isolation so a failed
/// enqueue never undoes the primary workflow transaction.
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed class NotificationServiceTests : PostgresFixture
{
    private const string DeclarationId = "GHE-2026-600001";
    private const long RecipientId = 97601;

    private const string Templates = """
        {"managerApproval":{"subject":"Approval required [Declaration ID]","body":"Hi [Approving Manager Name], review [Declaration ID] from [Team Member Name]."}}
        """;

    protected override string DatabaseName => "ghe_dotnet_notifications";

    [OneTimeSetUp]
    public async Task SeedAsync()
    {
        // One statement per command: Npgsql's extended protocol (used when a
        // command has parameters) rejects multi-statement command text.
        await ExecuteAsync("""
            INSERT INTO "Organization" (id, name, "shortCode", "updatedAt")
            VALUES (97501, 'Notify Org', 'NO', now())
            """);
        await ExecuteAsync("""
            INSERT INTO "User" (id, name, email, role, "teamMemberNumber", position, "organizationId", "updatedAt")
            VALUES (97601, 'Notify Approver', 'notify.approver@verify.test', 'approver', 'NO-1', 'Line Manager', 97501, now()),
                   (97602, 'Notify Declarer', 'notify.declarer@verify.test', 'teamMember', 'NO-2', 'Analyst', 97501, now())
            """);
        await ExecuteAsync("""
            INSERT INTO "SystemConfig" (id, "highValueThreshold", "mediumValueThreshold",
                "slaEscalationDays", "maxDeclarationsPerCounterparty", "maximumValue",
                "emailTemplate", "notificationTemplates")
            VALUES ('default', 1000, 1000, 3, 5, 1000000, 'template', '{}')
            ON CONFLICT (id) DO NOTHING
            """);
        await ExecuteAsync(
            """UPDATE "SystemConfig" SET "notificationTemplates" = $1 WHERE id = 'default'""",
            Templates);
    }

    [SetUp]
    public async Task ResetAsync()
    {
        await ExecuteAsync("""
            DELETE FROM "EmailOutbox";
            DELETE FROM "Declaration";
            INSERT INTO "Declaration" (id, type, value, status, priority, "organizationId",
                                       "declarerUserId", "updatedAt")
            VALUES ('GHE-2026-600001', 'Gift', 100, 'Pending', 'Low', 97501, 97602, now());
            INSERT INTO "DeclarationSnapshot" ("declarationPk", "declarerName", "employeeNumber",
                                               "positionTitle", department, "managerDisplayName")
            SELECT "declarationPk", 'Notify Declarer', 'NO-2', 'Analyst', 'Marketing', 'Notify Approver'
            FROM "Declaration" WHERE id = 'GHE-2026-600001';
            """);
    }

    private NotificationService Notifications(bool deliveryEnabled = true) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EMAIL_DELIVERY_ENABLED"] = deliveryEnabled ? "true" : "false",
        }).Build());

    private async Task EnqueueAsync(
        NotificationService service, long recipientId = RecipientId, string dedupeKey = "dedupe-1")
    {
        await using var connection = await DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await service.QueueNotificationSafelyAsync(
            connection, transaction, NotificationService.EventManagerApproval,
            DeclarationId, recipientId, dedupeKey);
        await transaction.CommitAsync();
    }

    [Test]
    public async Task Enqueue_writes_one_rendered_outbox_row()
    {
        await EnqueueAsync(Notifications());
        var row = await ReadOutboxAsync();
        Assert.Multiple(() =>
        {
            Assert.That(row.Subject, Is.EqualTo($"Approval required {DeclarationId}"));
            Assert.That(row.Body, Is.EqualTo(
                $"Hi Notify Approver, review {DeclarationId} from Notify Declarer."));
        });
    }

    [Test]
    public async Task Same_dedupe_key_yields_one_row()
    {
        // The enqueue deliberately swallows failures, so the meter records
        // the outcome (and error class) for diagnosis.
        var measurements = new List<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == NotificationMetrics.MeterName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            string? errorClass = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "error_class")
                {
                    errorClass = tag.Value?.ToString();
                }
            }
            measurements.Add($"{instrument.Name}:{value}{(errorClass is null ? "" : ":" + errorClass)}");
        });
        listener.Start();

        await EnqueueAsync(Notifications(), dedupeKey: "same-key");
        await EnqueueAsync(Notifications(), dedupeKey: "same-key");

        var rows = await CountAsync("""SELECT count(*) FROM "EmailOutbox" """);
        Assert.That(rows, Is.EqualTo(1), $"meters: {string.Join(",", measurements)}");
    }

    [Test]
    public async Task Disabled_delivery_writes_nothing()
    {
        await EnqueueAsync(Notifications(deliveryEnabled: false));
        Assert.That(await CountAsync("""SELECT count(*) FROM "EmailOutbox" """), Is.Zero);
    }

    [Test]
    public async Task Missing_recipient_is_skipped()
    {
        await EnqueueAsync(Notifications(), recipientId: 999_999);
        Assert.That(await CountAsync("""SELECT count(*) FROM "EmailOutbox" """), Is.Zero);
    }

    [TearDown]
    public async Task RestoreTemplatesAsync()
    {
        // The invalid-templates test corrupts the shared config on purpose.
        await ExecuteAsync(
            """UPDATE "SystemConfig" SET "notificationTemplates" = $1 WHERE id = 'default'""",
            Templates);
    }

    [Test]
    public async Task Invalid_templates_roll_back_only_the_notification_savepoint()
    {
        await ExecuteAsync("""
            UPDATE "SystemConfig" SET "notificationTemplates" = 'not-json' WHERE id = 'default'
            """);

        await using (var connection = await DataSource.OpenConnectionAsync())
        {
            await using var transaction = await connection.BeginTransactionAsync();
            await Notifications().QueueNotificationSafelyAsync(
                connection, transaction, NotificationService.EventManagerApproval,
                DeclarationId, RecipientId, "dedupe-bad");
            // The primary transaction is still usable after the savepoint rollback.
            await using var markerCommand = new NpgsqlCommand(
                """
                INSERT INTO "EmailOutbox" (event, "declarationId", "recipientEmail", subject, body, "dedupeKey")
                VALUES ('managerApproval', 'GHE-TEST', 'marker@example.test', 's', 'b', 'marker-key')
                """,
                connection, transaction);
            await markerCommand.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }

        var bad = await CountAsync("""SELECT count(*) FROM "EmailOutbox" WHERE "dedupeKey" = 'dedupe-bad'""");
        var marker = await CountAsync("""SELECT count(*) FROM "EmailOutbox" WHERE "dedupeKey" = 'marker-key'""");
        Assert.Multiple(() =>
        {
            Assert.That(bad, Is.Zero);
            Assert.That(marker, Is.EqualTo(1), "the primary transaction must survive the notification failure");
        });
    }

    private async Task<(string Subject, string Body)> ReadOutboxAsync()
    {
        await using var connection = await DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """SELECT subject, body FROM "EmailOutbox" ORDER BY id DESC LIMIT 1""", connection);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetString(0), reader.GetString(1));
    }
}
