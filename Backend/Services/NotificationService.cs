using Backend.Database;
using Backend.Configuration;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// Transactional notification enqueue ported from
/// <c>services/notificationService.ts</c>: authoritative declaration/recipient/
/// template resolution, placeholder rendering, stable SHA-256 dedupe keys, and
/// the PostgreSQL `enqueue_email_notification` procedure. Enqueue failures use
/// a savepoint, roll back only the notification attempt, and never undo an
/// approval/return/decline.
/// </summary>
public sealed partial class NotificationService(IConfiguration configuration)
{
    public const string EventManagerApproval = "managerApproval";
    public const string EventHrApproval = "hrApproval";
    public const string EventDeclarationReturned = "declarationReturned";
    public const string EventDeclarationDeclined = "declarationDeclined";
    public const string EventDeclarationApproved = "declarationApproved";

    private bool EmailDeliveryEnabled =>
        string.Equals(
            configuration[AppSettings.EmailDeliveryEnabled],
            "true",
            StringComparison.OrdinalIgnoreCase);

    public static string NotificationDedupeKey(
        string notificationEvent, string declarationId, long workflowStepId, long recipientId)
    {
        var stableInput = $"{notificationEvent}:{declarationId}:{workflowStepId}:{recipientId}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(stableInput));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>Queue in the caller's transaction without letting a mail/config
    /// problem undo a workflow decision.</summary>
    public async Task QueueNotificationSafelyAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string notificationEvent,
        string declarationId,
        long recipientId,
        string dedupeKey,
        string decision = "",
        CancellationToken cancellationToken = default)
    {
        if (!EmailDeliveryEnabled)
        {
            NotificationMetrics.RecordSkipped(notificationEvent, "delivery_disabled");
            return;
        }

        await transaction.SaveAsync("notification_enqueue", cancellationToken);
        try
        {
            var queued = await QueueNotificationAsync(
                connection, transaction, notificationEvent, declarationId, recipientId, dedupeKey, decision, cancellationToken);
            await transaction.ReleaseAsync("notification_enqueue", cancellationToken);
            if (queued)
            {
                NotificationMetrics.RecordEnqueued(notificationEvent);
            }
            else
            {
                NotificationMetrics.RecordSkipped(notificationEvent, "not_applicable");
            }
        }
        catch (PostgresException exception)
        {
            await transaction.RollbackAsync("notification_enqueue", cancellationToken);
            await transaction.ReleaseAsync("notification_enqueue", cancellationToken);
            // Sanitized error class only; never template/recipient content.
            NotificationMetrics.RecordEnqueueFailed(notificationEvent, exception.SqlState ?? "postgres_error");
        }
        catch (Exception exception)
        {
            await transaction.RollbackAsync("notification_enqueue", cancellationToken);
            await transaction.ReleaseAsync("notification_enqueue", cancellationToken);
            NotificationMetrics.RecordEnqueueFailed(notificationEvent, exception.GetType().Name);
        }
    }

    private async Task<bool> QueueNotificationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string notificationEvent,
        string declarationId,
        long recipientId,
        string dedupeKey,
        string decision,
        CancellationToken cancellationToken)
    {
        string? employeeName = null;
        string? recipientEmail = null;
        string? recipientName = null;
        string? templatesJson = null;

        const string declarationSql = """
            SELECT d.id, COALESCE(s."declarerName", du.name, '')
            FROM "Declaration" d
            LEFT JOIN "DeclarationSnapshot" s ON s."declarationPk" = d."declarationPk"
            LEFT JOIN "User" du ON du.id = d."declarerUserId"
            WHERE d.id = $1
            """;
        await using (var declarationCommand = new NpgsqlCommand(declarationSql, connection, transaction))
        {
            declarationCommand.Parameters.AddWithValue(declarationId);
            await using var reader = await declarationCommand.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                employeeName = reader.GetString(1);
            }
        }

        const string recipientSql = "SELECT name, email FROM \"User\" WHERE id = $1";
        await using (var recipientCommand = new NpgsqlCommand(recipientSql, connection, transaction))
        {
            recipientCommand.Parameters.AddWithValue(recipientId);
            await using var reader = await recipientCommand.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                recipientName = reader.GetString(0);
                recipientEmail = Db.GetNullableString(reader, 1);
            }
        }

        const string configSql = "SELECT \"notificationTemplates\" FROM \"SystemConfig\" WHERE id = 'default'";
        await using (var configCommand = new NpgsqlCommand(configSql, connection, transaction))
        {
            templatesJson = await configCommand.ExecuteScalarAsync(cancellationToken) as string;
        }

        if (employeeName is null || string.IsNullOrEmpty(recipientEmail))
        {
            return false;
        }

        var templateSubject = GetTemplateField(templatesJson, notificationEvent, "subject");
        var templateBody = GetTemplateField(templatesJson, notificationEvent, "body");
        if (templateSubject is null || templateBody is null)
        {
            return false;
        }

        var subject = Render(templateSubject, declarationId, employeeName, recipientName, decision).Trim();
        var body = Render(templateBody, declarationId, employeeName, recipientName, decision).Trim();

        await using var call = new NpgsqlCommand(
            "CALL public.enqueue_email_notification($1, $2, $3, $4, $5, $6)", connection, transaction);
        call.Parameters.AddWithValue(notificationEvent);
        call.Parameters.AddWithValue(declarationId);
        call.Parameters.AddWithValue(recipientEmail);
        call.Parameters.AddWithValue(subject);
        call.Parameters.AddWithValue(body);
        call.Parameters.AddWithValue(dedupeKey);
        await call.ExecuteNonQueryAsync(cancellationToken);
        return true;
    }

    private static string? GetTemplateField(string? templatesJson, string notificationEvent, string field)
    {
        if (string.IsNullOrEmpty(templatesJson))
        {
            return null;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(templatesJson);
            if (!document.RootElement.TryGetProperty(notificationEvent, out var template) ||
                template.ValueKind != System.Text.Json.JsonValueKind.Object ||
                !template.TryGetProperty(field, out var value) ||
                value.ValueKind != System.Text.Json.JsonValueKind.String)
            {
                return null;
            }

            return value.GetString();
        }
        catch (System.Text.Json.JsonException)
        {
            throw new InvalidOperationException("notification_templates_invalid");
        }
    }

    private static string Render(string template, string declarationId, string employee, string? recipientName, string decision)
    {
        return template
            .Replace("[Declaration ID]", declarationId, StringComparison.Ordinal)
            .Replace("[Team Member Name]", employee, StringComparison.Ordinal)
            .Replace("[Approving Manager Name]", recipientName ?? "", StringComparison.Ordinal)
            .Replace("[HR Approver Name]", recipientName ?? "", StringComparison.Ordinal)
            .Replace("[Manager Approval Option]", decision, StringComparison.Ordinal);
    }
}
