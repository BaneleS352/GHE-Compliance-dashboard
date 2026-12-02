using Backend.Contracts;
using Npgsql;

namespace Backend.Services;

public interface IUserService
{
    Task<UserDto?> GetByIdAsync(long id, CancellationToken ct);
    Task<IReadOnlyList<ManagerDto>> GetManagersAsync(long? organizationId, CancellationToken ct);
    Task<IReadOnlyList<string>> GetDepartmentsAsync(long? organizationId, CancellationToken ct);
    Task<IReadOnlyList<OrganizationDto>> GetOrganizationsAsync(CancellationToken ct);
    Task<IReadOnlyList<UserDto>> GetUsersAsync(string? search, string? role, int limit, int offset, CancellationToken ct);
}

public sealed class UserService : IUserService
{
    private readonly string _connectionString;

    public UserService(string connectionString)
    {
        _connectionString = connectionString;
    }

    public async Task<UserDto?> GetByIdAsync(long id, CancellationToken ct)
    {
        using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct);

        const string sql = @"
            SELECT u.id, u.name, u.email, u.role, u.is_active,
                   u.team_member_number, d.name AS department, u.position,
                   m.name AS lineManager, u.organization_id AS orgId
            FROM public.User u
            LEFT JOIN public.Department d ON d.id = u.department_id
            LEFT JOIN public.User m ON m.id = u.manager_id
            WHERE u.id = $1";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", id);

        using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        return new UserDto(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetBoolean(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetInt64(9).ToString(),
            null, // organizationName - needs separate query
            null, // providerSubject - not exposed
            null, // providerIssuer - not exposed
            false, false, null, null, null, null, null);
    }

    public async Task<IReadOnlyList<ManagerDto>> GetManagersAsync(long? organizationId, CancellationToken ct)
    {
        using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct);

        const string sql = @"
            SELECT u.id, u.name, u.email, u.position, u.department_id, u.organization_id
            FROM public.User u
            WHERE u.role IN ('Administrator', 'Approver')
              AND ($1 IS NULL OR u.organization_id = $1)
            ORDER BY u.name";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("orgId", organizationId ?? (object)DBNull.Value);

        var result = new List<ManagerDto>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new ManagerDto(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetInt64(4).ToString(),
                reader.IsDBNull(5) ? null : reader.GetInt64(5).ToString()));
        }
        return result;
    }

    public async Task<IReadOnlyList<string>> GetDepartmentsAsync(long? organizationId, CancellationToken ct)
    {
        using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct);

        const string sql = @"
            SELECT name FROM public.Department
            WHERE ($1 IS NULL OR organization_id = $1)
            ORDER BY name";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("orgId", organizationId ?? (object)DBNull.Value);

        var result = new List<string>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(reader.GetString(0));
        }
        return result;
    }

    public async Task<IReadOnlyList<OrganizationDto>> GetOrganizationsAsync(CancellationToken ct)
    {
        using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct);

        const string sql = "SELECT id, name, short_code FROM public.Organization ORDER BY name";
        using var cmd = new NpgsqlCommand(sql, conn);

        var result = new List<OrganizationDto>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new OrganizationDto(reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
        }
        return result;
    }

    public async Task<IReadOnlyList<UserDto>> GetUsersAsync(string? search, string? role, int limit, int offset, CancellationToken ct)
    {
        using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct);

        var where = "WHERE 1=1";
        if (!string.IsNullOrWhiteSpace(search))
            where += " AND (u.name ILIKE $1 OR u.email ILIKE $1)";
        if (!string.IsNullOrWhiteSpace(role))
            where += " AND u.role = $2";

        var sql = $@"
            SELECT u.id, u.name, u.email, u.role, u.is_active,
                   u.team_member_number, d.name AS department, u.position,
                   m.name AS lineManager, u.organization_id
            FROM public.User u
            LEFT JOIN public.Department d ON d.id = u.department_id
            LEFT JOIN public.User m ON m.id = u.manager_id
            {where}
            ORDER BY u.name
            LIMIT $3 OFFSET $4";

        using var cmd = new NpgsqlCommand(sql, conn);
        var paramIdx = 1;
        if (!string.IsNullOrWhiteSpace(search))
            cmd.Parameters.AddWithValue($"p{paramIdx++}", $"%{search}%");
        if (!string.IsNullOrWhiteSpace(role))
            cmd.Parameters.AddWithValue($"p{paramIdx++}", role);
        cmd.Parameters.AddWithValue($"p{paramIdx++}", limit);
        cmd.Parameters.AddWithValue($"p{paramIdx}", offset);

        var result = new List<UserDto>();
        using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new UserDto(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetBoolean(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetInt64(9).ToString(),
                null, null, null, false, false, null, null, null, null, null));
        }
        return result;
    }
}
