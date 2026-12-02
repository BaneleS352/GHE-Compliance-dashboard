using System.Text.Json;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// Append-only declaration audit event creation, performed in the same
/// transaction as the state change (port of <c>services/declarationAudit.ts
/// recordDeclarationAudit</c>). The database trigger
/// `reject_declaration_audit_mutation` remains the authoritative append-only
/// guarantee.
/// </summary>
public static class DeclarationAuditService
{
    public const string ActionCreated = "created";
    public const string ActionUpdated = "updated";
    public const string ActionDeleted = "deleted";
    public const string ActionSubmitted = "submitted";
    public const string ActionStatusOverridden = "status_overridden";

    public static async Task RecordAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long declarationPk,
        string declarationId,
        long? organizationId,
        long? actorUserId,
        string? actorName,
        string action,
        IReadOnlyList<string> changedFields,
        object? oldValues,
        object? newValues,
        CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO "DeclarationAuditEvent"
                ("declarationPk", "declarationId", "organizationId", "actorUserId", "actorName",
                 action, "changedFields", "oldValues", "newValues")
            VALUES ($1, $2, $3, $4, $5, $6, $7, CAST($8 AS jsonb), CAST($9 AS jsonb))
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue(declarationPk);
        command.Parameters.AddWithValue(declarationId);
        command.Parameters.AddWithValue(Database.Db.BigInt(organizationId));
        command.Parameters.AddWithValue(Database.Db.BigInt(actorUserId));
        command.Parameters.AddWithValue(Database.Db.Text(actorName));
        command.Parameters.AddWithValue(action);
        command.Parameters.AddWithValue(changedFields.ToArray());
        command.Parameters.AddWithValue(oldValues is null ? DBNull.Value : JsonSerializer.Serialize(oldValues));
        command.Parameters.AddWithValue(newValues is null ? DBNull.Value : JsonSerializer.Serialize(newValues));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
