using Npgsql;

namespace GheDiagnostics;

/// <summary>
/// Read-only email outbox contract check: database connectivity, the expected
/// <c>EmailOutbox</c> columns, and the <c>enqueue_email_notification</c>
/// procedure signature. It never calls the procedure and never enqueues mail;
/// schema changes remain the migration job's job.
/// </summary>
public static class EmailDatabaseDiagnostic
{
    public static readonly string[] ExpectedColumns =
    [
        "id", "event", "declarationId", "recipientEmail", "subject", "body", "dedupeKey",
        "status", "attemptCount", "maxAttempts", "nextAttemptAt", "lockedAt", "lockedBy",
        "sentAt", "providerMessageId", "lastErrorCode", "createdAt", "updatedAt",
    ];

    public static readonly string[] ExpectedProcedureArguments =
    [
        "p_event", "p_declaration_id", "p_recipient_email", "p_subject", "p_body", "p_dedupe_key",
    ];

    public static async Task<DiagnosticReport> RunAsync(
        NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        var stages = new List<DiagnosticStage>();
        void Stage(string name, bool passed, string code, string? hint = null) =>
            stages.Add(new DiagnosticStage(name, passed, code, hint));

        NpgsqlConnection connection;
        try
        {
            connection = await dataSource.OpenConnectionAsync(cancellationToken);
        }
        catch (NpgsqlException exception)
        {
            Stage("connection", false, "database_unavailable",
                $"Check DATABASE_URL and that PostgreSQL is running ({exception.GetType().Name}).");
            return new DiagnosticReport("email-db", stages);
        }

        await using (connection)
        {
            Stage("connection", true, "connected");

            var columns = new List<string>();
            await using (var columnCommand = new NpgsqlCommand(
                """
                SELECT column_name FROM information_schema.columns
                WHERE table_schema = 'public' AND table_name = 'EmailOutbox'
                """, connection))
            await using (var reader = await columnCommand.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    columns.Add(reader.GetString(0));
                }
            }

            var missing = ExpectedColumns.Except(columns, StringComparer.Ordinal).ToList();
            Stage("email_outbox_columns", missing.Count == 0,
                missing.Count == 0 ? $"columns={ExpectedColumns.Length}" : $"missing={missing.Count}",
                "The EmailOutbox schema differs from the API contract; run the deployment migration job.");

            var procedureArguments = "";
            var procedureKind = "";
            await using (var procedure = new NpgsqlCommand(
                """
                SELECT p.prokind::text, pg_get_function_arguments(p.oid)
                FROM pg_catalog.pg_proc p
                JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
                WHERE n.nspname = 'public' AND p.proname = 'enqueue_email_notification'
                """, connection))
            await using (var reader = await procedure.ExecuteReaderAsync(cancellationToken))
            {
                if (await reader.ReadAsync(cancellationToken))
                {
                    procedureKind = reader.GetString(0);
                    procedureArguments = reader.GetString(1);
                }
            }

            var argumentsMatch = procedureKind == "p" &&
                ExpectedProcedureArguments.All(argument =>
                    procedureArguments.Contains(argument, StringComparison.Ordinal));
            Stage("enqueue_procedure", argumentsMatch,
                argumentsMatch ? "signature_matches"
                    : procedureArguments.Length == 0 ? "procedure_missing" : "signature_drift",
                "Expected a procedure enqueue_email_notification(p_event, p_declaration_id, p_recipient_email, p_subject, p_body, p_dedupe_key).");
        }

        return new DiagnosticReport("email-db", stages);
    }
}
