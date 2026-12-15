using Backend.Crypto;
using Backend.Services;
using Npgsql;

namespace GheFixtures;

/// <summary>
/// Database seed for browsers/tests (port of <c>NodejsBackend/src/seed.ts</c>).
/// Writes the deterministic fixture dataset, provider identity links for the
/// throwaway test issuer, workflow step rows, and system config. Refuses to
/// run against production unless GHE_ALLOW_PROD_SEED=1.
/// </summary>
internal static class SeedCommand
{
    /// <summary>Environment-driven switches for the seed, passed explicitly so
    /// tests do not mutate process environment variables.</summary>
    internal sealed record SeedOptions(
        bool LocalAuthEnabled, bool TestIdentitySeed, string? OidcIssuer, string? NodeEnv);

    public static async Task<int> RunAsync(string[] args)
    {
        _ = args;
        var options = new SeedOptions(
            LocalAuthEnabled: string.Equals(FixtureEnv.Get("LOCAL_AUTH_ENABLED"), "true", StringComparison.OrdinalIgnoreCase),
            TestIdentitySeed: string.Equals(FixtureEnv.Get("GHE_TEST_IDENTITY_SEED"), "true", StringComparison.OrdinalIgnoreCase),
            OidcIssuer: FixtureEnv.Get("OIDC_ISSUER")?.Trim(),
            NodeEnv: FixtureEnv.Get("NODE_ENV"));
        if (string.Equals(options.NodeEnv, "production", StringComparison.OrdinalIgnoreCase) &&
            FixtureEnv.Get("GHE_ALLOW_PROD_SEED") != "1")
        {
            Console.Error.WriteLine("{\"event\":\"seed_blocked\",\"errorName\":\"ProductionSeedRefused\"}");
            return 1;
        }

        var databaseUrl = FixtureEnv.Get("DATABASE_URL")
            ?? throw new InvalidOperationException("DATABASE_URL is required for the seed");
        var connectionString = PostgresUrl.Parse(databaseUrl);

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await SeedAsync(connection, options, log: true);
        return 0;
    }

    /// <summary>Runs the full fixture seed on an open connection. Idempotent:
    /// every write is an upsert or a guarded insert.</summary>
    internal static async Task SeedAsync(NpgsqlConnection connection, SeedOptions options, bool log = false)
    {
        void Log(string message)
        {
            if (log)
            {
                Console.WriteLine(message);
            }
        }

        await using var transaction = await connection.BeginTransactionAsync();

        Log("Seeding database...");

        foreach (var organization in SeedData.Organizations)
        {
            await ExecAsync(connection, transaction, """
                INSERT INTO "Organization" (id, name, "shortCode", "createdAt", "updatedAt")
                VALUES ($1, $2, $3, now(), now())
                ON CONFLICT (id) DO UPDATE
                  SET name = EXCLUDED.name, "shortCode" = EXCLUDED."shortCode", "updatedAt" = now()
                """, organization.Id, organization.Name, organization.ShortCode);
        }

        Log($"Seeded {SeedData.Organizations.Length} organizations");

        // Department master rows first: departmentId is the sole department source.
        var departmentIdByUser = new Dictionary<long, long?>();
        foreach (var user in SeedData.Users)
        {
            departmentIdByUser[user.Id] = await ResolveDepartmentIdAsync(
                connection, transaction, user.Department, user.OrganizationId);
        }

        foreach (var user in SeedData.Users)
        {
            await ExecAsync(connection, transaction, """
                INSERT INTO "User"
                    (id, name, email, role, "teamMemberNumber", "departmentId", position, "managerId", "organizationId", "createdAt", "updatedAt")
                VALUES ($1, $2, $3, $4, $5, $6, $7, NULL, $8, now(), now())
                ON CONFLICT (id) DO UPDATE
                  SET name = EXCLUDED.name, email = EXCLUDED.email, role = EXCLUDED.role,
                      "teamMemberNumber" = EXCLUDED."teamMemberNumber",
                      "departmentId" = EXCLUDED."departmentId", position = EXCLUDED.position,
                      "managerId" = NULL, "organizationId" = EXCLUDED."organizationId",
                      "updatedAt" = now()
                """, user.Id, user.Name, user.Email, user.Role, user.TeamMemberNumber,
                DbValue(departmentIdByUser[user.Id]), user.Position, DbValue(user.OrganizationId));
        }

        if (options.LocalAuthEnabled)
        {
            if (string.Equals(options.NodeEnv, "production", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Refusing to seed local credentials in production");
            }

            var passwordHash = ScryptPasswordHasher.Hash("LocalDevPassword!2026");
            await ExecAsync(connection, transaction, """
                UPDATE "User"
                SET "localAuthEnabled" = true, "passwordHash" = $1, "passwordEnrollmentRequired" = true, "updatedAt" = now()
                WHERE id = ANY($2)
                """, passwordHash, new long[] { 1, 3, 4, 5 });
            Log("Seeded local employee-ID credentials for development stub users");
        }

        foreach (var user in SeedData.Users)
        {
            if (user.ManagerId is null)
            {
                continue;
            }

            await ExecAsync(connection, transaction,
                """UPDATE "User" SET "managerId" = $1, "updatedAt" = now() WHERE id = $2""",
                user.ManagerId.Value, user.Id);
        }

        if (options.TestIdentitySeed)
        {
            if (string.Equals(options.NodeEnv, "production", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Refusing to seed test provider identities in production");
            }

            var issuer = options.OidcIssuer;
            if (string.IsNullOrEmpty(issuer))
            {
                throw new InvalidOperationException("GHE_TEST_IDENTITY_SEED requires OIDC_ISSUER");
            }

            long? bootstrapAdmin = null;
            await using (var admin = new NpgsqlCommand(
                """SELECT id FROM "User" WHERE email = 'admin@hb.co.za'""", connection, transaction))
            {
                var value = await admin.ExecuteScalarAsync();
                bootstrapAdmin = value is null or DBNull ? null : Convert.ToInt64(value);
            }

            if (bootstrapAdmin is null)
            {
                throw new InvalidOperationException("Local test identity seed requires the seeded admin account");
            }

            foreach (var email in new[]
            {
                "admin@hb.co.za", "nomvula@hb.co.za", "sipho@hb.co.za", "lindiwe@hb.co.za",
                "sipho.n@npn.co.za",
            })
            {
                var subject = $"test-oid-e2e-{email}";
                long targetId;
                string? existingSubject;
                string? existingIssuer;
                await using (var target = new NpgsqlCommand(
                    """SELECT id, "providerSubject", "providerIssuer" FROM "User" WHERE email = $1""",
                    connection, transaction))
                {
                    target.Parameters.AddWithValue(email);
                    await using var reader = await target.ExecuteReaderAsync();
                    if (!await reader.ReadAsync())
                    {
                        throw new InvalidOperationException($"Local test identity account not found: {email}");
                    }

                    targetId = reader.GetInt64(0);
                    existingSubject = reader.IsDBNull(1) ? null : reader.GetString(1);
                    existingIssuer = reader.IsDBNull(2) ? null : reader.GetString(2);
                }

                if (existingSubject is not null && (existingSubject != subject || existingIssuer != issuer))
                {
                    throw new InvalidOperationException($"Refusing to replace an existing provider link for {email}");
                }

                if (existingSubject is null)
                {
                    await using var link = new NpgsqlCommand(
                        """
                        UPDATE "User" SET "providerSubject" = $1, "providerIssuer" = $2, "updatedAt" = now()
                        WHERE id = $3 AND "providerSubject" IS NULL
                        """, connection, transaction);
                    link.Parameters.AddWithValue(subject);
                    link.Parameters.AddWithValue(issuer);
                    link.Parameters.AddWithValue(targetId);
                    if (await link.ExecuteNonQueryAsync() != 1)
                    {
                        throw new InvalidOperationException($"Concurrent provider-link change for {email}");
                    }

                    await ExecAsync(connection, transaction, """
                        INSERT INTO "IdentityLinkAudit"
                            ("targetUserId", "actorUserId", "actorType", "providerIssuer", "providerSubject", "evidenceReference")
                        VALUES ($1, $2, 'admin', $3, $4, 'local-test-seed')
                        """, targetId, bootstrapAdmin.Value, issuer, subject);
                }
            }

            Log("Linked local test accounts to the throwaway provider with audit records");
        }

        Log($"Seeded {SeedData.Users.Length} users");

        // Counterparties: one row per (organizationId, name) from declaration data.
        var counterpartyIdByKey = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var declaration in SeedData.Declarations)
        {
            var key = CounterpartyKey(declaration.OrganizationId, declaration.Counterparty);
            if (counterpartyIdByKey.ContainsKey(key))
            {
                continue;
            }

            counterpartyIdByKey[key] = await ResolveCounterpartyIdAsync(
                connection, transaction, declaration.Counterparty.Trim(),
                declaration.OrganizationId, declaration.ContactPerson);
        }

        Log($"Seeded {counterpartyIdByKey.Count} counterparties");

        var (highThreshold, mediumThreshold) = await ReadPriorityThresholdsAsync(connection, transaction);
        var declarationPkById = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var declaration in SeedData.Declarations)
        {
            var priority = DeclarationPriorityPolicy.ForValue(declaration.Value, highThreshold, mediumThreshold);
            var counterpartyId = counterpartyIdByKey[CounterpartyKey(declaration.OrganizationId, declaration.Counterparty)];
            var eventDate = ParseDate(declaration.Date);
            var submittedAt = ParseDate(declaration.Submitted);

            long declarationPk;
            await using (var upsert = new NpgsqlCommand("""
                INSERT INTO "Declaration"
                    (id, type, value, status, priority, "organizationId", "eventDate", "submittedAt",
                     "declarerUserId", "currentApproverUserId", "counterpartyId", "createdAt", "updatedAt")
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, now(), now())
                ON CONFLICT (id) DO UPDATE
                  SET type = EXCLUDED.type, value = EXCLUDED.value, status = EXCLUDED.status,
                      priority = EXCLUDED.priority, "organizationId" = EXCLUDED."organizationId",
                      "eventDate" = EXCLUDED."eventDate", "submittedAt" = EXCLUDED."submittedAt",
                      "declarerUserId" = EXCLUDED."declarerUserId",
                      "currentApproverUserId" = EXCLUDED."currentApproverUserId",
                      "counterpartyId" = EXCLUDED."counterpartyId", "updatedAt" = now()
                RETURNING "declarationPk"
                """, connection, transaction))
            {
                upsert.Parameters.AddWithValue(declaration.Id);
                upsert.Parameters.AddWithValue(declaration.Type);
                upsert.Parameters.AddWithValue(declaration.Value);
                upsert.Parameters.AddWithValue(declaration.Status);
                upsert.Parameters.AddWithValue(priority);
                upsert.Parameters.AddWithValue(DbValue(declaration.OrganizationId));
                upsert.Parameters.AddWithValue(eventDate);
                upsert.Parameters.AddWithValue(submittedAt);
                upsert.Parameters.AddWithValue(declaration.EmployeeId);
                upsert.Parameters.AddWithValue(DbValue(declaration.ApproverId));
                upsert.Parameters.AddWithValue(counterpartyId);
                declarationPk = Convert.ToInt64(await upsert.ExecuteScalarAsync());
            }

            declarationPkById[declaration.Id] = declarationPk;

            await ExecAsync(connection, transaction, """
                INSERT INTO "DeclarationSnapshot"
                    ("declarationPk", "declarerName", "employeeNumber", "positionTitle", department, "managerDisplayName", "capturedAt")
                VALUES ($1, $2, $3, $4, $5, $6, now())
                ON CONFLICT ("declarationPk") DO NOTHING
                """, declarationPk, declaration.Employee, declaration.TeamMemberNumber,
                declaration.Position, declaration.Department, DbValue(declaration.LineManager));

            await ExecAsync(connection, transaction, """
                INSERT INTO "DeclarationDetail"
                    ("declarationPk", description, occasion, relationship, "receivedGiven", "fromField",
                     "contactPerson", "biddingProcess", "contractNegotiation", instances, "publicOfficial", substantiation)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)
                ON CONFLICT ("declarationPk") DO UPDATE
                  SET description = EXCLUDED.description, occasion = EXCLUDED.occasion,
                      relationship = EXCLUDED.relationship, "receivedGiven" = EXCLUDED."receivedGiven",
                      "fromField" = EXCLUDED."fromField", "contactPerson" = EXCLUDED."contactPerson",
                      "biddingProcess" = EXCLUDED."biddingProcess",
                      "contractNegotiation" = EXCLUDED."contractNegotiation",
                      instances = EXCLUDED.instances, "publicOfficial" = EXCLUDED."publicOfficial",
                      substantiation = EXCLUDED.substantiation
                """, declarationPk, declaration.Description, declaration.Occasion,
                declaration.Relationship, declaration.ReceivedGiven, declaration.FromField,
                declaration.ContactPerson, declaration.BiddingProcess,
                DbValue(declaration.ContractNegotiation), declaration.Instances,
                declaration.PublicOfficial, DbValue(declaration.Substantiation));
        }

        Log($"Seeded {SeedData.Declarations.Length} declarations (+ snapshots/details)");

        // Teams from declaration team strings (best-effort, under the snapshot department).
        foreach (var declaration in SeedData.Declarations)
        {
            if (string.IsNullOrEmpty(declaration.Team) || declaration.OrganizationId is null)
            {
                continue;
            }

            long? departmentId = null;
            await using (var department = new NpgsqlCommand(
                """SELECT id FROM "Department" WHERE "organizationId" = $1 AND name = $2""",
                connection, transaction))
            {
                department.Parameters.AddWithValue(declaration.OrganizationId.Value);
                department.Parameters.AddWithValue(declaration.Department);
                var value = await department.ExecuteScalarAsync();
                departmentId = value is null or DBNull ? null : Convert.ToInt64(value);
            }

            if (departmentId is null)
            {
                continue;
            }

            await ExecAsync(connection, transaction, """
                INSERT INTO "Team" ("departmentId", name, "createdAt", "updatedAt")
                VALUES ($1, $2, now(), now())
                ON CONFLICT ("departmentId", name) DO NOTHING
                """, departmentId.Value, declaration.Team);
        }

        foreach (var rule in SeedData.WorkflowRules)
        {
            await ExecAsync(connection, transaction, """
                INSERT INTO "WorkflowRule" (id, name, condition, priority, "createdAt", "updatedAt")
                VALUES ($1, $2, $3, $4, now(), now())
                ON CONFLICT (id) DO UPDATE
                  SET name = EXCLUDED.name, condition = EXCLUDED.condition, priority = EXCLUDED.priority, "updatedAt" = now()
                """, rule.Id, rule.Name, rule.Condition, rule.Priority);
        }

        foreach (var step in SeedData.WorkflowRuleSteps)
        {
            await ExecAsync(connection, transaction, """
                INSERT INTO "WorkflowRuleStep" ("ruleId", "order", role, label)
                VALUES ($1, $2, $3, $4)
                ON CONFLICT ("ruleId", "order") DO UPDATE SET role = EXCLUDED.role, label = EXCLUDED.label
                """, step.RuleId, step.Order, step.Role, step.Label);
        }

        Log($"Seeded {SeedData.WorkflowRules.Length} workflow rules (+ {SeedData.WorkflowRuleSteps.Length} rule steps)");

        foreach (var instance in SeedData.WorkflowInstances)
        {
            var declaration = SeedData.Declarations.FirstOrDefault(d => d.Id == instance.DeclarationId);
            var declarationPk = declarationPkById[instance.DeclarationId];
            var ruleId = declaration is not null && declaration.Value >= highThreshold ? 2L : 1L;

            long instanceId;
            await using (var find = new NpgsqlCommand(
                """SELECT id FROM "WorkflowInstance" WHERE "declarationPk" = $1""", connection, transaction))
            {
                find.Parameters.AddWithValue(declarationPk);
                var found = await find.ExecuteScalarAsync();
                instanceId = found is null or DBNull ? 0 : Convert.ToInt64(found);
            }

            if (instanceId == 0)
            {
                await using var insert = new NpgsqlCommand("""
                    INSERT INTO "WorkflowInstance" ("declarationPk", "ruleId", "createdAt", "updatedAt")
                    VALUES ($1, $2, now(), now()) RETURNING id
                    """, connection, transaction);
                insert.Parameters.AddWithValue(declarationPk);
                insert.Parameters.AddWithValue(ruleId);
                instanceId = Convert.ToInt64(await insert.ExecuteScalarAsync());
            }
            else
            {
                await ExecAsync(connection, transaction,
                    """UPDATE "WorkflowInstance" SET "ruleId" = $1, "updatedAt" = now() WHERE id = $2""",
                    ruleId, instanceId);
            }

            var validUserIds = await ValidUserIdsAsync(connection, transaction, instance.Steps);
            foreach (var step in instance.Steps)
            {
                var assigneeId = step.Assignee is not null && validUserIds.Contains(step.Assignee.Value) ? step.Assignee : null;
                var decidedById = step.DecidedById is not null && validUserIds.Contains(step.DecidedById.Value) ? step.DecidedById : null;
                await using var upsert = new NpgsqlCommand("""
                    INSERT INTO "WorkflowInstanceStep"
                        ("instanceId", "declarationPk", "stepOrder", role, label, "assigneeId", "assigneeName",
                         status, decision, notes, "decidedAt", "decidedById", "decidedByName", "createdAt", "updatedAt")
                    VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, now(), now())
                    ON CONFLICT ("instanceId", "stepOrder") DO UPDATE
                      SET role = EXCLUDED.role, label = EXCLUDED.label, "assigneeId" = EXCLUDED."assigneeId",
                          "assigneeName" = EXCLUDED."assigneeName", status = EXCLUDED.status,
                          decision = EXCLUDED.decision, notes = EXCLUDED.notes,
                          "decidedAt" = EXCLUDED."decidedAt", "decidedById" = EXCLUDED."decidedById",
                          "decidedByName" = EXCLUDED."decidedByName", "updatedAt" = now()
                    """, connection, transaction);
                upsert.Parameters.AddWithValue(instanceId);
                upsert.Parameters.AddWithValue(declarationPk);
                upsert.Parameters.AddWithValue(step.Order);
                upsert.Parameters.AddWithValue(step.Role);
                upsert.Parameters.AddWithValue(step.Label);
                upsert.Parameters.AddWithValue(DbValue(assigneeId));
                upsert.Parameters.AddWithValue(string.IsNullOrEmpty(step.AssigneeName) ? "Unknown" : step.AssigneeName);
                upsert.Parameters.AddWithValue(step.Status);
                upsert.Parameters.AddWithValue(DbValue(step.Decision));
                upsert.Parameters.AddWithValue(step.Notes ?? "");
                upsert.Parameters.AddWithValue(step.DecidedAt is null ? DBNull.Value : ParseTimestamp(step.DecidedAt));
                upsert.Parameters.AddWithValue(DbValue(decidedById));
                upsert.Parameters.AddWithValue(DbValue(step.DecidedByName));
                await upsert.ExecuteNonQueryAsync();
            }

            await ExecAsync(connection, transaction, """
                DELETE FROM "WorkflowInstanceStep"
                WHERE "instanceId" = $1 AND "stepOrder" <> ALL($2)
                """, instanceId, instance.Steps.Select(s => s.Order).ToArray());
        }

        Log($"Seeded {SeedData.WorkflowInstances.Length} workflow instances (+ step rows)");

        await ResetIdentitySequencesAsync(connection, transaction);

        await ExecAsync(connection, transaction, """
            INSERT INTO "SystemConfig"
                (id, "highValueThreshold", "mediumValueThreshold", "slaEscalationDays",
                 "maxDeclarationsPerCounterparty", "maximumValue", "emailTemplate", "notificationTemplates")
            VALUES ('default', 1000, 1000, 3, 5, 1000000, $1, $2)
            ON CONFLICT (id) DO NOTHING
            """, SeedData.DefaultEmailTemplate, SeedData.DefaultNotificationTemplates);

        foreach (var option in SeedData.ApprovalOptions)
        {
            await ExecAsync(connection, transaction, """
                INSERT INTO "ApprovalOption" (id, value, label)
                VALUES ($1, $2, $3)
                ON CONFLICT (id) DO UPDATE SET value = EXCLUDED.value, label = EXCLUDED.label
                """, option.Id, option.Value, option.Label);
        }

        await transaction.CommitAsync();
        Log("Seeded system config and approval options");
        Log("Seed users have no passwords: sign-in is provider-managed (Entra ID).");
    }

    private static string CounterpartyKey(long? organizationId, string name) =>
        $"{(organizationId is null ? "" : organizationId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))}||{name.Trim()}";

    private static async Task<long?> ResolveDepartmentIdAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string? name, long? organizationId)
    {
        var clean = (name ?? "").Trim();
        if (clean.Length == 0 || organizationId is null)
        {
            return null;
        }

        async Task<long?> SelectAsync()
        {
            await using var select = new NpgsqlCommand(
                """SELECT id FROM "Department" WHERE name = $1 AND "organizationId" = $2 LIMIT 1""",
                connection, transaction);
            select.Parameters.AddWithValue(clean);
            select.Parameters.AddWithValue(organizationId.Value);
            var value = await select.ExecuteScalarAsync();
            return value is null or DBNull ? null : Convert.ToInt64(value);
        }

        var existing = await SelectAsync();
        if (existing is not null)
        {
            return existing;
        }

        await using (var create = new NpgsqlCommand("""
            INSERT INTO "Department" (name, "organizationId", "createdAt", "updatedAt")
            VALUES ($1, $2, now(), now())
            ON CONFLICT ("organizationId", name) DO NOTHING
            RETURNING id
            """, connection, transaction))
        {
            create.Parameters.AddWithValue(clean);
            create.Parameters.AddWithValue(organizationId.Value);
            var created = await create.ExecuteScalarAsync();
            if (created is not null and not DBNull)
            {
                return Convert.ToInt64(created);
            }
        }

        return await SelectAsync();
    }

    private static async Task<long> ResolveCounterpartyIdAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        string name, long? organizationId, string? contactName)
    {
        if (organizationId is not null)
        {
            await using var upsert = new NpgsqlCommand("""
                INSERT INTO "Counterparty" (name, "organizationId", "contactName", "createdAt", "updatedAt")
                VALUES ($1, $2, $3, now(), now())
                ON CONFLICT (name, "organizationId") DO NOTHING
                RETURNING id
                """, connection, transaction);
            upsert.Parameters.AddWithValue(name);
            upsert.Parameters.AddWithValue(organizationId.Value);
            upsert.Parameters.AddWithValue(DbValue(contactName));
            var created = await upsert.ExecuteScalarAsync();
            if (created is not null and not DBNull)
            {
                return Convert.ToInt64(created);
            }
        }

        await using (var lookup = new NpgsqlCommand(
            """SELECT id FROM "Counterparty" WHERE name = $1 AND "organizationId" IS NOT DISTINCT FROM $2 LIMIT 1""",
            connection, transaction))
        {
            lookup.Parameters.AddWithValue(name);
            lookup.Parameters.AddWithValue(DbValue(organizationId));
            var value = await lookup.ExecuteScalarAsync();
            if (value is not null and not DBNull)
            {
                return Convert.ToInt64(value);
            }
        }

        await using var createGlobal = new NpgsqlCommand("""
            INSERT INTO "Counterparty" (name, "organizationId", "contactName", "createdAt", "updatedAt")
            VALUES ($1, $2, $3, now(), now())
            RETURNING id
            """, connection, transaction);
        createGlobal.Parameters.AddWithValue(name);
        createGlobal.Parameters.AddWithValue(DbValue(organizationId));
        createGlobal.Parameters.AddWithValue(DbValue(contactName));
        return Convert.ToInt64(await createGlobal.ExecuteScalarAsync());
    }

    private static async Task<(decimal High, decimal Medium)> ReadPriorityThresholdsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand(
            """SELECT "highValueThreshold", "mediumValueThreshold" FROM "SystemConfig" WHERE id = 'default'""",
            connection, transaction);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return (1000m, 1000m);
        }

        return (reader.GetDecimal(0), reader.GetDecimal(1));
    }

    private static async Task<HashSet<long>> ValidUserIdsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<SeedStep> steps)
    {
        var ids = steps
            .SelectMany(step => new[] { step.Assignee, step.DecidedById })
            .Where(id => id is not null)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();
        if (ids.Length == 0)
        {
            return [];
        }

        var valid = new HashSet<long>();
        await using var command = new NpgsqlCommand("""SELECT id FROM "User" WHERE id = ANY($1)""", connection, transaction);
        command.Parameters.AddWithValue(ids);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            valid.Add(reader.GetInt64(0));
        }

        return valid;
    }

    private static async Task ResetIdentitySequencesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        // Derived from the catalog: a hard-coded list silently misses new
        // identity columns after a migration.
        var targets = new List<(string Table, string Column)>();
        await using (var discover = new NpgsqlCommand("""
            SELECT table_name, column_name
            FROM information_schema.columns
            WHERE table_schema = 'public' AND is_identity = 'YES'
            ORDER BY table_name, column_name
            """, connection, transaction))
        await using (var reader = await discover.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                targets.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        foreach (var (table, column) in targets)
        {
            // Identifiers come from the catalog, never from user input.
            await using var command = new NpgsqlCommand($"""
                SELECT setval(
                    pg_get_serial_sequence('"{table}"', '{column}'),
                    COALESCE((SELECT MAX("{column}") FROM "{table}"), 0) + 1,
                    false)
                """, connection, transaction);
            await command.ExecuteNonQueryAsync();
        }
    }

    private static DateTime ParseDate(string value) =>
        DateTime.ParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);

    private static DateTime ParseTimestamp(string value) =>
        DateTime.Parse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);

    private static object DbValue<T>(T? value) where T : struct =>
        value.HasValue ? value.Value : DBNull.Value;

    private static object DbValue(string? value) => value is null ? DBNull.Value : value;

    private static async Task ExecAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, params object[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter);
        }

        await command.ExecuteNonQueryAsync();
    }
}
