using System.Text.Json;
using Backend.Contracts;
using Backend.Database;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// Admin dashboard, system configuration, approval options, dropdowns, and
/// organization management. Port of <c>routes/admin/config.ts</c>,
/// <c>routes/admin/dashboard.ts</c>.
/// </summary>
public sealed class AdminConfigService(NpgsqlDataSource dataSource)
{
    private static readonly string[] NotificationEventNames =
    [
        "managerApproval",
        "hrApproval",
        "declarationReturned",
        "declarationDeclined",
        "declarationApproved",
    ];

    private static readonly DropdownsDto DomainDropdowns = new(
        Departments: [],
        Categories: ["Gift", "Hospitality", "Entertainment"],
        Occasions: ["Business Meeting", "Milestone", "Festive", "Relationship Maintenance", "Other"],
        ReceivedGiven: ["Received", "Given"],
        BiddingProcess: ["Yes", "No", "N/A"],
        PublicOfficial: ["Yes", "No"],
        Relationships: ["Yes", "No"],
        PartyTypes: ["Supplier", "Customer", "Team Member"]);

    // ---------- Dashboard ----------

    public async Task<AdminDashboardResponse> GetDashboardAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT
                (SELECT COUNT(*) FROM "User")::bigint,
                (SELECT COUNT(*) FROM "Declaration")::bigint,
                (SELECT COUNT(*) FROM "WorkflowRule")::bigint,
                (SELECT "highValueThreshold" FROM "SystemConfig" WHERE id = 'default')
            """;

        await using var command = new NpgsqlCommand(sql, await dataSource.OpenConnectionAsync(cancellationToken));
        // Disposing the command does not dispose the connection it was built
        // with; without this the pooled connection is never returned.
        await using var _conn = command.Connection;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new AdminDashboardResponse(0, 0, 0, 1000m);
        }

        return new AdminDashboardResponse(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            Db.GetNullableDecimal(reader, 3) ?? 1000m);
    }

    // ---------- System configuration ----------

    public async Task<SystemConfigPublicDto?> GetPublicConfigAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT "highValueThreshold", "mediumValueThreshold", "maximumValue", "slaEscalationDays"
            FROM "SystemConfig" WHERE id = 'default'
            """;

        await using var command = new NpgsqlCommand(sql, await dataSource.OpenConnectionAsync(cancellationToken));
        // Disposing the command does not dispose the connection it was built
        // with; without this the pooled connection is never returned.
        await using var _conn = command.Connection;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new SystemConfigPublicDto(
            reader.GetDecimal(0), reader.GetDecimal(1),
            reader.GetDecimal(2), reader.GetInt32(3));
    }

    public async Task<SystemConfigDto?> GetFullConfigAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT "highValueThreshold", "mediumValueThreshold", "slaEscalationDays",
                   "maxDeclarationsPerCounterparty", "maximumValue", "emailTemplate", "notificationTemplates"
            FROM "SystemConfig" WHERE id = 'default'
            """;

        await using var command = new NpgsqlCommand(sql, await dataSource.OpenConnectionAsync(cancellationToken));
        // Disposing the command does not dispose the connection it was built
        // with; without this the pooled connection is never returned.
        await using var _conn = command.Connection;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new SystemConfigDto(
            reader.GetDecimal(0), reader.GetDecimal(1), reader.GetInt32(2),
            reader.GetInt32(3), reader.GetDecimal(4),
            reader.GetString(5), reader.GetString(6));
    }

    public async Task<SystemConfigDto> UpdateConfigAsync(
        UpdateSystemConfigRequest request, CancellationToken cancellationToken)
    {
        // Node schema: maximumValue is optional and defaults to 1,000,000
        // when omitted; explicit values must be positive.
        var maximumValue = request.MaximumValue ?? 1_000_000m;
        ValidateMoney(request.HighValueThreshold, nameof(request.HighValueThreshold));
        ValidateMoney(request.MediumValueThreshold, nameof(request.MediumValueThreshold));
        ValidateMoney(maximumValue, nameof(request.MaximumValue));

        if (maximumValue <= 0)
        {
            throw DomainException.BadRequest("maximum_value_positive", "Maximum value must be positive");
        }

        if (request.MediumValueThreshold > request.HighValueThreshold)
        {
            throw DomainException.BadRequest(
                "medium_exceeds_high",
                "Medium priority threshold must not exceed the high-value threshold");
        }

        if (request.SlaEscalationDays < 0 || request.SlaEscalationDays > 3_650)
        {
            throw DomainException.BadRequest("sla_days_out_of_range", "slaEscalationDays must be between 0 and 3650");
        }

        if (request.MaxDeclarationsPerCounterparty < 0 || request.MaxDeclarationsPerCounterparty > 100_000)
        {
            throw DomainException.BadRequest(
                "counterparty_cap_out_of_range",
                "maxDeclarationsPerCounterparty must be between 0 and 100000");
        }

        if (string.IsNullOrEmpty(request.EmailTemplate))
        {
            throw DomainException.BadRequest("email_template_required", "emailTemplate is required");
        }

        var notificationTemplates = request.NotificationTemplates ?? "{}";
        if (request.NotificationTemplates is not null)
        {
            ValidateNotificationTemplates(request.NotificationTemplates);
        }

        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        const string sql = """
            UPDATE "SystemConfig"
            SET "highValueThreshold" = $1, "mediumValueThreshold" = $2,
                "slaEscalationDays" = $3, "maxDeclarationsPerCounterparty" = $4,
                "maximumValue" = $5, "emailTemplate" = $6, "notificationTemplates" = $7
            WHERE id = 'default'
            RETURNING "highValueThreshold", "mediumValueThreshold", "slaEscalationDays",
                      "maxDeclarationsPerCounterparty", "maximumValue", "emailTemplate", "notificationTemplates"
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(request.HighValueThreshold);
        command.Parameters.AddWithValue(request.MediumValueThreshold);
        command.Parameters.AddWithValue(request.SlaEscalationDays);
        command.Parameters.AddWithValue(request.MaxDeclarationsPerCounterparty);
        command.Parameters.AddWithValue(maximumValue);
        command.Parameters.AddWithValue(request.EmailTemplate);
        command.Parameters.AddWithValue(notificationTemplates);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw DomainException.NotFound("config_not_found");
        }

        return new SystemConfigDto(
            reader.GetDecimal(0), reader.GetDecimal(1), reader.GetInt32(2),
            reader.GetInt32(3), reader.GetDecimal(4),
            reader.GetString(5), reader.GetString(6));
    }

    internal static void ValidateMoney(decimal value, string field)
    {
        if (value < 0)
        {
            throw DomainException.BadRequest("money_out_of_range", $"{field} must be a finite nonnegative amount");
        }

        if (value > 10_000_000m)
        {
            throw DomainException.BadRequest("money_out_of_range", $"{field} must not exceed 10000000");
        }

        if (value != decimal.Round(value, 2))
        {
            throw DomainException.BadRequest("money_precision", $"{field} must have no more than two decimal places");
        }
    }

    internal static void ValidateNotificationTemplates(string value)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(value);
        }
        catch (JsonException)
        {
            throw DomainException.BadRequest("invalid_templates", "Invalid notification templates: all five event templates require a subject and body");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw DomainException.BadRequest("invalid_templates", "Invalid notification templates: all five event templates require a subject and body");
            }

            foreach (var eventName in NotificationEventNames)
            {
                if (!document.RootElement.TryGetProperty(eventName, out var template) ||
                    template.ValueKind != JsonValueKind.Object ||
                    !template.TryGetProperty("subject", out var subject) ||
                    subject.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(subject.GetString()) ||
                    !template.TryGetProperty("body", out var body) ||
                    body.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(body.GetString()))
                {
                    throw DomainException.BadRequest("invalid_templates", "Invalid notification templates: all five event templates require a subject and body");
                }
            }
        }
    }

    // ---------- Dropdowns ----------

    public async Task<DropdownsDto> GetDropdownsAsync(long? organizationId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT name FROM "Department"
            WHERE $1 IS NULL OR "organizationId" = $1
            ORDER BY name ASC
            """;

        var departments = new List<string>();
        await using var command = new NpgsqlCommand(sql, await dataSource.OpenConnectionAsync(cancellationToken));
        // Disposing the command does not dispose the connection it was built
        // with; without this the pooled connection is never returned.
        await using var _conn = command.Connection;
        command.Parameters.AddWithValue(Db.BigInt(organizationId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            departments.Add(reader.GetString(0));
        }

        return DomainDropdowns with { Departments = departments };
    }

    // ---------- Approval options ----------

    public async Task<IReadOnlyList<ApprovalOptionDto>> GetApprovalOptionsAsync(CancellationToken cancellationToken)
    {
        const string sql = "SELECT id, value, label FROM \"ApprovalOption\" ORDER BY id ASC";
        var options = new List<ApprovalOptionDto>();
        await using var command = new NpgsqlCommand(sql, await dataSource.OpenConnectionAsync(cancellationToken));
        // Disposing the command does not dispose the connection it was built
        // with; without this the pooled connection is never returned.
        await using var _conn = command.Connection;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            options.Add(new ApprovalOptionDto(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }

        return options;
    }

    public async Task<ApprovalOptionDto> CreateApprovalOptionAsync(
        ApprovalOptionUpsertRequest request, CancellationToken cancellationToken)
    {
        ValidateApprovalOption(request.Id, request.Value, request.Label);
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        const string sql = """
            INSERT INTO "ApprovalOption" (id, value, label)
            VALUES ($1, $2, $3)
            RETURNING id, value, label
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(request.Id);
        command.Parameters.AddWithValue(request.Value);
        command.Parameters.AddWithValue(request.Label);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw DomainException.Conflict("option_conflict");
            }

            // Node returns only {value,label} on create (documented contract
            // discrepancy with the frontend ApprovalOption type); first-cutover
            // parity keeps the omission (plan §Phase 4).
            return new ApprovalOptionDto(reader.GetString(0), reader.GetString(1), reader.GetString(2));
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw DomainException.Conflict("duplicate_option", "An option with this id already exists");
        }
    }

    public async Task<ApprovalOptionDto> UpdateApprovalOptionAsync(
        string id, ApprovalOptionUpdateRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Value) || request.Value.Length > 64 ||
            string.IsNullOrWhiteSpace(request.Label) || request.Label.Length > 200)
        {
            throw DomainException.BadRequest("invalid_option", "value and label are required within length limits");
        }

        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        const string sql = """
            UPDATE "ApprovalOption" SET value = $1, label = $2
            WHERE id = $3
            RETURNING id, value, label
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(request.Value);
        command.Parameters.AddWithValue(request.Label);
        command.Parameters.AddWithValue(id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw DomainException.NotFound("option_not_found", "Approval option not found");
        }

        return new ApprovalOptionDto(reader.GetString(0), reader.GetString(1), reader.GetString(2));
    }

    public async Task<MessageResponse> DeleteApprovalOptionAsync(string id, CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        await using var command = new NpgsqlCommand(
            "DELETE FROM \"ApprovalOption\" WHERE id = $1", connection);
        command.Parameters.AddWithValue(id);
        var affected = await command.ExecuteNonQueryAsync(cancellationToken);
        if (affected == 0)
        {
            throw DomainException.NotFound("option_not_found", "Approval option not found");
        }

        return new MessageResponse("Approval option deleted");
    }

    private static void ValidateApprovalOption(string id, string value, string label)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 64 ||
            !id.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-') ||
            string.IsNullOrWhiteSpace(value) || value.Length > 64 ||
            string.IsNullOrWhiteSpace(label) || label.Length > 200)
        {
            throw DomainException.BadRequest(
                "invalid_option",
                "id (A–Z, 0–9, _-) , value, and label are required within length limits");
        }
    }

    // ---------- Organizations ----------

    public async Task<IReadOnlyList<OrganizationDto>> GetOrganizationsAsync(CancellationToken cancellationToken)
    {
        const string sql = "SELECT id, name, \"shortCode\" FROM \"Organization\" ORDER BY name ASC";
        var organizations = new List<OrganizationDto>();
        await using var command = new NpgsqlCommand(sql, await dataSource.OpenConnectionAsync(cancellationToken));
        // Disposing the command does not dispose the connection it was built
        // with; without this the pooled connection is never returned.
        await using var _conn = command.Connection;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            organizations.Add(new OrganizationDto(reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
        }

        return organizations;
    }

    public async Task<OrganizationDto> CreateOrganizationAsync(OrganizationDto request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.ShortCode))
        {
            throw DomainException.BadRequest("invalid_request");
        }

        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        const string sql = """
            INSERT INTO "Organization" (name, "shortCode", "updatedAt")
            VALUES ($1, $2, now())
            RETURNING id, name, "shortCode"
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(request.Name);
        command.Parameters.AddWithValue(request.ShortCode);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            return new OrganizationDto(reader.GetInt64(0), reader.GetString(1), reader.GetString(2));
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw DomainException.Conflict("duplicate_organization", "Organization with this name or short code already exists");
        }
    }

    public async Task<OrganizationDto> UpdateOrganizationAsync(
        long id, OrganizationDto request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.ShortCode))
        {
            throw DomainException.BadRequest("invalid_request");
        }

        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        const string sql = """
            UPDATE "Organization" SET name = $1, "shortCode" = $2, "updatedAt" = now()
            WHERE id = $3
            RETURNING id, name, "shortCode"
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(request.Name);
        command.Parameters.AddWithValue(request.ShortCode);
        command.Parameters.AddWithValue(id);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw DomainException.NotFound("organization_not_found");
            }

            return new OrganizationDto(reader.GetInt64(0), reader.GetString(1), reader.GetString(2));
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw DomainException.Conflict("duplicate_organization", "Organization with this name or short code already exists");
        }
    }

    public async Task<MessageResponse> DeleteOrganizationAsync(long id, CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        const string referenceCheck = """
            SELECT
                (SELECT COUNT(*) FROM "User" WHERE "organizationId" = $1)::bigint +
                (SELECT COUNT(*) FROM "Declaration" WHERE "organizationId" = $1)::bigint
            """;
        await using (var check = new NpgsqlCommand(referenceCheck, connection, transaction))
        {
            check.Parameters.AddWithValue(id);
            var references = (long)(await check.ExecuteScalarAsync(cancellationToken))!;
            if (references > 0)
            {
                throw DomainException.BadRequest(
                    "organization_in_use", "Cannot delete organization with associated users or declarations");
            }
        }

        await using var command = new NpgsqlCommand(
            "DELETE FROM \"Organization\" WHERE id = $1", connection, transaction);
        command.Parameters.AddWithValue(id);
        var affected = await command.ExecuteNonQueryAsync(cancellationToken);
        if (affected == 0)
        {
            throw DomainException.NotFound("organization_not_found");
        }

        await transaction.CommitAsync(cancellationToken);
        return new MessageResponse("Organization deleted");
    }
}
