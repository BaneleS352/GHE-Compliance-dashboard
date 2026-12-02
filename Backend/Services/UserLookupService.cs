using Backend.Security;
using Npgsql;

namespace Backend.Services;

public sealed class UserLookupService : IUserLookup
{
    private readonly string _connectionString;

    public UserLookupService(string connectionString)
    {
        _connectionString = connectionString;
    }

    public async Task<CurrentUser?> ResolveByProviderSubjectAsync(
        string providerSubject,
        CancellationToken cancellationToken = default)
    {
        using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(cancellationToken);

        const string sql = @"
            SELECT u.id, u.name, u.email, u.role,
                   u.organization_id AS orgId, u.department_id AS deptId,
                   u.manager_id AS mgrId,
                   u.local_auth_enabled,
                   u.password_enrollment_required,
                   d.name AS departmentName,
                   m.name AS managerName
            FROM public.User u
            LEFT JOIN public.Department d ON d.id = u.department_id
            LEFT JOIN public.User m ON m.id = u.manager_id
            WHERE u.providerSubject = $1";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("providerSubject", providerSubject);

        using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return new CurrentUser
        {
            Id = (long)reader.GetInt64(0),
            Name = reader.GetString(1),
            Email = reader.GetString(2),
            Role = reader.GetString(3),
            IsAdmin = reader.GetString(3) == "Administrator",
            OrganizationId = reader.IsDBNull(4) ? null : reader.GetInt64(4).ToString(),
            Department = reader.IsDBNull(9) ? null : reader.GetString(9),
            ManagerId = reader.IsDBNull(6) ? null : reader.GetInt64(6).ToString(),
            LineManagerName = reader.IsDBNull(10) ? null : reader.GetString(10),
            LocalAuthEnabled = reader.GetBoolean(7),
            PasswordEnrollmentRequired = reader.IsDBNull(8) ? false : reader.GetBoolean(8),
        };
    }
}
