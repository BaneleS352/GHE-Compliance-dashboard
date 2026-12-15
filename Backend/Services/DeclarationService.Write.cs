using System.Security.Cryptography;
using Backend.Contracts;
using Backend.Database;
using Backend.Security;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// Declaration lifecycle write paths: create, edit, delete, submit, and the
/// admin status override. Ports the mutation halves of
/// <c>routes/declarations.ts</c>: row-lock rechecks, snapshot identity rules,
/// exact cents, append-only audit, and transactional notification enqueue.
/// </summary>
public sealed partial class DeclarationService
{
    private const string MoneyCentsInvalid = "Amount must have no more than two decimal places";

    private static void ValidateMoney(decimal value)
    {
        if (value < 0)
        {
            throw DomainException.BadRequest("invalid_request");
        }

        if (value != decimal.Round(value, 2))
        {
            throw DomainException.BadRequest("invalid_request", MoneyCentsInvalid);
        }
    }

    private static readonly string[] ValidTypes = DeclarationType.All;

    private static string FormatMaxValue(decimal maximum) =>
        maximum % 1m == 0
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"R{maximum:N0}").Replace(",", " ", StringComparison.Ordinal)
            : maximum.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<bool> LockDeclarationRowAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long declarationPk,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT \"declarationPk\" FROM \"Declaration\" WHERE \"declarationPk\" = $1 FOR UPDATE",
            connection, transaction);
        command.Parameters.AddWithValue(declarationPk);
        return await command.ExecuteScalarAsync(cancellationToken) is not (null or DBNull);
    }

    private static async Task<long?> GetDeclarationPkAsync(
        NpgsqlConnection connection, string publicId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT \"declarationPk\" FROM \"Declaration\" WHERE id = $1", connection);
        command.Parameters.AddWithValue(publicId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? null : Convert.ToInt64(value);
    }

    private static async Task<ConfigurationRow?> LoadSystemConfigAsync(
        NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT "highValueThreshold", "mediumValueThreshold", "maximumValue"
            FROM "SystemConfig" WHERE id = 'default'
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new ConfigurationRow(reader.GetDecimal(0), reader.GetDecimal(1), reader.GetDecimal(2))
            : null;
    }

    private sealed record ConfigurationRow(decimal High, decimal Medium, decimal Maximum);

    /// <summary>Resolves profile-owned declaration identity from the declarer
    /// user row (port of `resolveDeclarationIdentity`): each link resolves
    /// independently; callers apply their own completeness policy.</summary>
    private sealed record DeclarationIdentity(
        string Name,
        string TeamMemberNumber,
        string Position,
        string? Department,
        string? ManagerDisplayName,
        long? OrganizationId);

    private static async Task<DeclarationIdentity?> ResolveDeclarationIdentityAsync(
        NpgsqlConnection connection, long userPk, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT u.name, u."teamMemberNumber", u.position, d.name AS department,
                   m.name AS manager, u."organizationId"
            FROM "User" u
            LEFT JOIN "Department" d ON d.id = u."departmentId"
            LEFT JOIN "User" m ON m.id = u."managerId"
            WHERE u.id = $1
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(userPk);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new DeclarationIdentity(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            Db.GetNullableString(reader, 3)?.Trim() is { Length: > 0 } department ? department : null,
            Db.GetNullableString(reader, 4)?.Trim() is { Length: > 0 } manager ? manager : null,
            Db.GetNullableInt64(reader, 5));
    }

    private static async Task<long?> ResolveCounterpartyIdAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string name,
        long? organizationId, string? contactName, CancellationToken cancellationToken)
    {
        var clean = name.Trim();
        if (clean.Length == 0)
        {
            return null;
        }

        // Fast path: existing row (same transaction visibility as the insert below).
        await using (var existing = new NpgsqlCommand(
            """
            SELECT id FROM "Counterparty"
            WHERE name = $1 AND "organizationId" IS NOT DISTINCT FROM $2
            """, connection, transaction))
        {
            existing.Parameters.AddWithValue(clean);
            existing.Parameters.AddWithValue(Db.BigInt(organizationId));
            var found = await existing.ExecuteScalarAsync(cancellationToken);
            if (found is not null and not DBNull)
            {
                return Convert.ToInt64(found);
            }
        }

        // Insert; on scoped-name conflict fall through to select. The unique constraint
        // is Counterparty_name_organizationId_key (name, organizationId). PostgreSQL
        // treats NULL organizationIds as distinct under a plain UNIQUE constraint, so
        // null-org rows never conflict (same as Node's find/create path).
        await using (var create = new NpgsqlCommand(
            """
            INSERT INTO "Counterparty" (name, "organizationId", "contactName", "updatedAt")
            VALUES ($1, $2, $3, now())
            ON CONFLICT ON CONSTRAINT "Counterparty_name_organizationId_key" DO NOTHING
            RETURNING id
            """, connection, transaction))
        {
            create.Parameters.AddWithValue(clean);
            create.Parameters.AddWithValue(Db.BigInt(organizationId));
            create.Parameters.AddWithValue(Db.Text(contactName is { Length: > 200 } ? contactName[..200] : contactName));
            var inserted = await create.ExecuteScalarAsync(cancellationToken);
            if (inserted is not null and not DBNull)
            {
                return Convert.ToInt64(inserted);
            }
        }

        // Conflict (or global null-org case where partial index didn't apply): select the row.
        await using (var select = new NpgsqlCommand(
            """
            SELECT id FROM "Counterparty"
            WHERE name = $1 AND "organizationId" IS NOT DISTINCT FROM $2
            """, connection, transaction))
        {
            select.Parameters.AddWithValue(clean);
            select.Parameters.AddWithValue(Db.BigInt(organizationId));
            var value = await select.ExecuteScalarAsync(cancellationToken);
            return value is null or DBNull ? null : Convert.ToInt64(value);
        }
    }

    private static async Task CaptureDeclarationSnapshotAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long declarationPk,
        string declarerName, string teamMemberNumber, string position, string department,
        string? managerDisplayName, bool insertOnly, CancellationToken cancellationToken)
    {
        if (insertOnly)
        {
            const string insertSql = """
                INSERT INTO "DeclarationSnapshot"
                    ("declarationPk", "declarerName", "employeeNumber", "positionTitle", "department", "managerDisplayName")
                VALUES ($1, $2, $3, $4, $5, $6)
                """;
            await using var command = new NpgsqlCommand(insertSql, connection, transaction);
            command.Parameters.AddWithValue(declarationPk);
            command.Parameters.AddWithValue(declarerName);
            command.Parameters.AddWithValue(teamMemberNumber);
            command.Parameters.AddWithValue(position);
            command.Parameters.AddWithValue(department);
            command.Parameters.AddWithValue(Db.Text(managerDisplayName));
            await command.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        // Snapshot is immutable after first capture: the upsert has no update
        // path so later calls cannot rewrite historical declarer context.
        const string upsertSql = """
            INSERT INTO "DeclarationSnapshot"
                ("declarationPk", "declarerName", "employeeNumber", "positionTitle", "department", "managerDisplayName")
            VALUES ($1, $2, $3, $4, $5, $6)
            ON CONFLICT ("declarationPk") DO NOTHING
            """;
        await using var upsert = new NpgsqlCommand(upsertSql, connection, transaction);
        upsert.Parameters.AddWithValue(declarationPk);
        upsert.Parameters.AddWithValue(declarerName);
        upsert.Parameters.AddWithValue(teamMemberNumber);
        upsert.Parameters.AddWithValue(position);
        upsert.Parameters.AddWithValue(department);
        upsert.Parameters.AddWithValue(Db.Text(managerDisplayName));
        await upsert.ExecuteNonQueryAsync(cancellationToken);
    }

    internal sealed record DetailFields(
        string Description,
        string Occasion,
        string Relationship,
        string ReceivedGiven,
        string From,
        string ContactPerson,
        string BiddingProcess,
        string? ContractNegotiation,
        string Instances,
        string PublicOfficial,
        string? Substantiation);

    private static async Task SyncDeclarationDetailAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long declarationPk,
        DetailFields detail, CancellationToken cancellationToken)
    {
        const string upsertSql = """
            INSERT INTO "DeclarationDetail"
                ("declarationPk", description, occasion, relationship, "receivedGiven", "fromField",
                 "contactPerson", "biddingProcess", "contractNegotiation", instances, "publicOfficial", substantiation)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)
            ON CONFLICT ("declarationPk") DO UPDATE SET
                description = EXCLUDED.description, occasion = EXCLUDED.occasion,
                relationship = EXCLUDED.relationship, "receivedGiven" = EXCLUDED."receivedGiven",
                "fromField" = EXCLUDED."fromField", "contactPerson" = EXCLUDED."contactPerson",
                "biddingProcess" = EXCLUDED."biddingProcess",
                "contractNegotiation" = EXCLUDED."contractNegotiation",
                instances = EXCLUDED.instances, "publicOfficial" = EXCLUDED."publicOfficial",
                substantiation = EXCLUDED.substantiation
            """;
        await using var command = new NpgsqlCommand(upsertSql, connection, transaction);
        command.Parameters.AddWithValue(declarationPk);
        command.Parameters.AddWithValue(detail.Description);
        command.Parameters.AddWithValue(detail.Occasion);
        command.Parameters.AddWithValue(detail.Relationship);
        command.Parameters.AddWithValue(detail.ReceivedGiven);
        command.Parameters.AddWithValue(detail.From);
        command.Parameters.AddWithValue(detail.ContactPerson);
        command.Parameters.AddWithValue(detail.BiddingProcess);
        command.Parameters.AddWithValue(Db.Text(detail.ContractNegotiation));
        command.Parameters.AddWithValue(detail.Instances);
        command.Parameters.AddWithValue(detail.PublicOfficial);
        command.Parameters.AddWithValue(Db.Text(detail.Substantiation));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // ---------- POST /api/declarations ----------

    public async Task<DeclarationResponse> CreateAsync(
        CurrentUser caller, CreateDeclarationRequest request, CancellationToken cancellationToken)
    {
        ValidateCreateRequest(request);
        ValidateMoney(request.Value);

        var employeePk = ParseNumericId(request.EmployeeId, "Expected a numeric identifier");
        var callerPk = caller.Id;
        if (UserAccessPolicy.IsTeamMember(caller) && employeePk != callerPk)
        {
            throw DomainException.Forbidden("cannot_create_other_user", "Cannot create declaration for another user");
        }

        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var _ = connection;
        var config = await LoadSystemConfigAsync(connection, cancellationToken);
        var maximumValue = config?.Maximum ?? 1_000_000m;
        if (request.Value > maximumValue)
        {
            throw DomainException.BadRequest(
                "maximum_value_exceeded",
                $"Maximum value exceeded. Please enter an amount of {FormatMaxValue(maximumValue)} or less to continue.");
        }

        // Client priority is retained in the request contract for
        // compatibility, but the persisted label is derived from the value and
        // server config (server-derived, never trusted from the client).
        var priority = DeclarationPriorityPolicy.ForValue(
            request.Value, config?.High ?? 1000m, config?.Medium ?? 1000m);

        var publicId = await GenerateDeclarationIdAsync(connection, cancellationToken);

        var identity = await ResolveDeclarationIdentityAsync(connection, employeePk, cancellationToken);
        if (identity is null)
        {
            throw DomainException.NotFound("user_not_found");
        }

        // Company, department, manager, and declarer details come from the
        // signed-in staff profile. Client values are accepted only for wire
        // compatibility and never determine the declaration identity.
        long? bodyOrg = request.OrganizationId is { Length: > 0 } && long.TryParse(request.OrganizationId, out var bodyOrgPk)
            ? bodyOrgPk
            : null;
        long? callerOrg = caller.OrganizationId is { Length: > 0 } && long.TryParse(caller.OrganizationId, out var callerOrgPk)
            ? callerOrgPk
            : null;
        if (bodyOrg is not null)
        {
            await using var bodyOrgCheck = new NpgsqlCommand(
                "SELECT 1 FROM \"Organization\" WHERE id = $1", connection);
            bodyOrgCheck.Parameters.AddWithValue(bodyOrg.Value);
            if (await bodyOrgCheck.ExecuteScalarAsync(cancellationToken) is null)
            {
                throw DomainException.BadRequest("invalid_organization", "Invalid organizationId");
            }
        }

        if (bodyOrg is not null && bodyOrg != identity.OrganizationId)
        {
            throw DomainException.Forbidden(
                "cannot_create_other_organization", "Cannot create declaration for another organization");
        }

        if (callerOrg is not null && callerOrg != identity.OrganizationId && !UserAccessPolicy.IsAdmin(caller))
        {
            throw DomainException.Forbidden(
                "cannot_create_other_organization", "Cannot create declaration for another organization");
        }

        var organizationId = identity.OrganizationId;

        if (organizationId is not null)
        {
            await using var orgCheck = new NpgsqlCommand(
                "SELECT 1 FROM \"Organization\" WHERE id = $1", connection);
            orgCheck.Parameters.AddWithValue(organizationId.Value);
            if (await orgCheck.ExecuteScalarAsync(cancellationToken) is null)
            {
                throw DomainException.BadRequest("invalid_organization", "Invalid organizationId");
            }
        }

        if (string.IsNullOrWhiteSpace(identity.Name) ||
            string.IsNullOrWhiteSpace(identity.TeamMemberNumber) ||
            string.IsNullOrWhiteSpace(identity.Position) ||
            string.IsNullOrWhiteSpace(identity.Department) ||
            string.IsNullOrWhiteSpace(identity.ManagerDisplayName) ||
            identity.OrganizationId is null)
        {
            throw DomainException.BadRequest(
                "incomplete_profile",
                "Complete the HIS-owned team member profile before creating a declaration");
        }

        var eventDate = WorkflowService.ParseDateSafe(request.Date);
        var submittedAt = WorkflowService.ParseDateSafe(request.Submitted);

        // Declaration snapshots are copied from the staff profile; no
        // client-supplied identity field is used for the historical record.
        var snapshotDepartment = identity.Department;
        var snapshotManager = identity.ManagerDisplayName;

        long declarationPk;
        var sanitizedCounterparty = Sanitizer.Strip(request.Counterparty);
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            var counterpartyId = await ResolveCounterpartyIdAsync(
                connection, transaction, sanitizedCounterparty, organizationId,
                Sanitizer.StripNullable(request.ContactPerson), cancellationToken);

            const string insertSql = """
                INSERT INTO "Declaration"
                    (id, type, value, status, priority, "organizationId", "eventDate", "submittedAt",
                     "declarerUserId", "currentApproverUserId", "counterpartyId", "updatedAt")
                VALUES ($1, $2, $3, 'Draft', $4, $5, $6, $7, $8, $9, $10, now())
                RETURNING "declarationPk"
                """;
            await using var insert = new NpgsqlCommand(insertSql, connection, transaction);
            insert.Parameters.AddWithValue(publicId);
            insert.Parameters.AddWithValue(Sanitizer.Strip(request.Type));
            insert.Parameters.AddWithValue(request.Value);
            insert.Parameters.AddWithValue(priority);
            insert.Parameters.AddWithValue(Db.BigInt(organizationId));
            // eventDate is a DATE column: bind it without a time zone so the
            // calendar date is stored exactly regardless of server time zone.
            insert.Parameters.AddWithValue(Db.CalendarDate(eventDate));
            insert.Parameters.AddWithValue(Db.Timestamp(submittedAt));
            insert.Parameters.AddWithValue(Db.BigInt(employeePk));
            insert.Parameters.AddWithValue(Db.BigInt(ParseNullableNumericId(request.ApproverId)));
            insert.Parameters.AddWithValue(Db.BigInt(counterpartyId));
            declarationPk = (long)(await insert.ExecuteScalarAsync(cancellationToken))!;

            await CaptureDeclarationSnapshotAsync(
                connection, transaction, declarationPk,
                Sanitizer.Strip(identity.Name),
                Sanitizer.Strip(identity.TeamMemberNumber),
                Sanitizer.Strip(identity.Position),
                Sanitizer.Strip(snapshotDepartment),
                snapshotManager,
                insertOnly: true,
                cancellationToken);

            await SyncDeclarationDetailAsync(
                connection, transaction, declarationPk,
                new DetailFields(
                    Sanitizer.Strip(request.Description),
                    Sanitizer.Strip(request.Occasion),
                    Sanitizer.Strip(request.Relationship),
                    Sanitizer.Strip(request.ReceivedGiven),
                    Sanitizer.Strip(request.From),
                    Sanitizer.Strip(request.ContactPerson),
                    Sanitizer.Strip(request.BiddingProcess),
                    Sanitizer.StripNullable(request.ContractNegotiation),
                    Sanitizer.Strip(request.Instances),
                    Sanitizer.Strip(request.PublicOfficial),
                    Sanitizer.StripNullable(request.Substantiation)),
                cancellationToken);

            await DeclarationAuditService.RecordAsync(
                connection, transaction, declarationPk, publicId, organizationId,
                callerPk, caller.Name, DeclarationAuditService.ActionCreated,
                ["type", "value", "priority", "eventDate", "submittedAt", "snapshot", "detail", "counterparty"],
                oldValues: null,
                newValues: new
                {
                    type = Sanitizer.Strip(request.Type),
                    value = request.Value,
                    status = "Draft",
                    priority,
                    eventDate,
                    submittedAt,
                    declarerUserId = employeePk,
                    counterparty = sanitizedCounterparty,
                    snapshot = new
                    {
                        declarerName = Sanitizer.Strip(identity.Name),
                        employeeNumber = Sanitizer.Strip(identity.TeamMemberNumber),
                        positionTitle = Sanitizer.Strip(identity.Position),
                        department = Sanitizer.Strip(snapshotDepartment),
                        managerDisplayName = snapshotManager,
                    },
                    detail = new
                    {
                        description = Sanitizer.Strip(request.Description),
                        occasion = Sanitizer.Strip(request.Occasion),
                        relationship = Sanitizer.Strip(request.Relationship),
                        receivedGiven = Sanitizer.Strip(request.ReceivedGiven),
                        from = Sanitizer.Strip(request.From),
                        contactPerson = Sanitizer.Strip(request.ContactPerson),
                        biddingProcess = Sanitizer.Strip(request.BiddingProcess),
                        contractNegotiation = Sanitizer.StripNullable(request.ContractNegotiation),
                        instances = Sanitizer.Strip(request.Instances),
                        publicOfficial = Sanitizer.Strip(request.PublicOfficial),
                        substantiation = Sanitizer.StripNullable(request.Substantiation),
                    },
                },
                cancellationToken);

            await transaction.CommitAsync(cancellationToken);
        }

        var created = await LoadRowByPkAsync(connection, declarationPk, cancellationToken);
        if (created is null)
        {
            throw DomainException.BadRequest("readback_failed", "Failed to read back the created declaration");
        }

        return MapResponse(created, await LoadFilesAsync(connection, declarationPk, cancellationToken));
    }

    private static long ParseNumericId(string? value, string error)
    {
        var trimmed = value?.Trim() ?? "";
        if (!long.TryParse(trimmed, out var parsed) || parsed <= 0)
        {
            throw DomainException.BadRequest("invalid_request", error);
        }

        return parsed;
    }

    private static long? ParseNullableNumericId(string? value) =>
        long.TryParse(value?.Trim(), out var parsed) ? parsed : null;

    private static void ValidateCreateRequest(CreateDeclarationRequest request)
    {
        var failures =
            string.IsNullOrWhiteSpace(request.Employee) ||
            string.IsNullOrWhiteSpace(request.EmployeeId) ||
            request.TeamMemberNumber is null ||
            request.LineManager is null ||
            request.Position is null ||
            request.Department is null ||
            !ValidTypes.Contains(request.Type, StringComparer.Ordinal) ||
            string.IsNullOrWhiteSpace(request.Counterparty) ||
            request.Submitted is null ||
            request.Priority is null ||
            request.Description is { Length: > 10_000 } ||
            request.Relationship is null ||
            request.ReceivedGiven is null ||
            request.From is null ||
            request.ContactPerson is null ||
            request.BiddingProcess is null ||
            request.Occasion is null ||
            request.Date is null ||
            request.Instances is null ||
            request.PublicOfficial is null;
        if (failures)
        {
            throw DomainException.BadRequest("invalid_request");
        }
    }

    private static async Task<string> GenerateDeclarationIdAsync(
        NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var year = DateTime.UtcNow.Year;
        for (var attempts = 0; attempts < 5; attempts++)
        {
            var candidate = $"GHE-{year}-{RandomNumberGenerator.GetInt32(100000, 999999)}";
            await using var check = new NpgsqlCommand(
                "SELECT 1 FROM \"Declaration\" WHERE id = $1", connection);
            check.Parameters.AddWithValue(candidate);
            if (await check.ExecuteScalarAsync(cancellationToken) is null)
            {
                return candidate;
            }
        }

        return $"GHE-{year}-{Guid.NewGuid().ToString("N")[..8]}";
    }
}
