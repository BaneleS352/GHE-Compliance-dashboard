using Backend.Database;
using Npgsql;

namespace Backend.Security;

/// <summary>Cross-organization access is granted only to the explicitly
/// configured, active HR approver, and only for declarations assigned to that
/// account's HR workflow step.</summary>
public static class ConfiguredHrApproverAccess
{
    public static bool IsConfiguredApprover(CurrentUser user, string? employeeCode) =>
        !string.IsNullOrWhiteSpace(employeeCode) &&
        UserAccessPolicy.IsApprover(user) && user.IsActive &&
        string.Equals(user.TeamMemberNumber?.Trim(), employeeCode.Trim(), StringComparison.OrdinalIgnoreCase);

    public static async Task<bool> IsAssignedToHrStepAsync(
        NpgsqlConnection connection, long declarationPk, long userId,
        CancellationToken cancellationToken, NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT EXISTS (
                SELECT 1 FROM "WorkflowInstanceStep"
                WHERE "declarationPk" = $1 AND role = 'hr' AND "assigneeId" = $2)
            """, connection, transaction);
        command.Parameters.AddWithValue(declarationPk);
        command.Parameters.AddWithValue(userId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}
