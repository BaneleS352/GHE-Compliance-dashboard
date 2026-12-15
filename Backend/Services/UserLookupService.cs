using Backend.Database;
using Backend.Configuration;
using Backend.Security;
using Npgsql;

namespace Backend.Services;

public sealed class UserLookupService : IUserLookup
{
    private const string UserSelect = """
        SELECT u.id, u.name, u.email, u.role, u."isActive",
               u."organizationId", u."managerId",
               u."localAuthEnabled", u."passwordEnrollmentRequired",
               d.name AS departmentName, m.name AS managerName,
               u."teamMemberNumber",
               EXISTS (
                   SELECT 1 FROM "User" reports
                   WHERE reports."managerId" = u.id AND reports."isActive" = true)
        FROM "User" u
        LEFT JOIN "Department" d ON d.id = u."departmentId"
        LEFT JOIN "User" m ON m.id = u."managerId"
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly string _expectedIssuer;
    private readonly HashSet<string> _adminEmployeeCodes;
    private readonly string? _hrApproverEmployeeCode;

    public UserLookupService(NpgsqlDataSource dataSource, IConfiguration configuration)
    {
        _dataSource = dataSource;
        _adminEmployeeCodes = configuration[AppSettings.AdminEmployeeCodes]?
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(code => code.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _hrApproverEmployeeCode = configuration[AppSettings.HrApproverEmployeeCode]?.Trim();
        // Local permissions bind to the persisted issuer AND subject; email
        // and role claims are never the authority (plan §Stage 1 item 5).
        // Empty-string env values fall back like unset ones (Node || parity).
        var issuer = configuration[AppSettings.OidcIssuer];
        if (string.IsNullOrWhiteSpace(issuer)) issuer = configuration[AppSettings.OidcAuthority];
        _expectedIssuer = string.IsNullOrWhiteSpace(issuer)
            ? throw new InvalidOperationException("OIDC issuer configuration is required.")
            : issuer;
    }

    public async Task<CurrentUser?> ResolveByProviderSubjectAsync(
        string providerSubject, CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        await using var cmd = new NpgsqlCommand(
            UserSelect + " WHERE u.\"providerSubject\" = $1 AND u.\"providerIssuer\" = $2", conn);
        cmd.Parameters.AddWithValue(providerSubject);
        cmd.Parameters.AddWithValue(_expectedIssuer);

        return await ReadUserAsync(cmd, cancellationToken);
    }

    public async Task<CurrentUser?> ResolveByLocalAuthIdAsync(
        long userId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(
            UserSelect + """
             WHERE u.id = $1 AND u."localAuthEnabled" = true
               AND u."isActive" = true AND u."passwordEnrollmentRequired" = false
               AND u."passwordHash" IS NOT NULL
            """, conn);
        cmd.Parameters.AddWithValue(userId);
        return await ReadUserAsync(cmd, cancellationToken);
    }

    private async Task<CurrentUser?> ReadUserAsync(
        NpgsqlCommand cmd, CancellationToken cancellationToken)
    {
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var role = reader.GetString(3);
        var isActive = reader.GetBoolean(4);
        var teamMemberNumber = reader.GetString(11).Trim();

        return new CurrentUser
        {
            Id = reader.GetInt64(0),
            Name = reader.GetString(1),
            Email = reader.GetString(2),
            Role = role,
            IsActive = isActive,
            IsAdmin = isActive &&
                (role == UserAccessPolicy.AdminRole ||
                 (_adminEmployeeCodes.Count > 0 &&
                  _adminEmployeeCodes.Contains(teamMemberNumber))),
            IsApprover = isActive &&
                (role == UserAccessPolicy.ApproverRole ||
                 reader.GetBoolean(12) ||
                 (!string.IsNullOrWhiteSpace(_hrApproverEmployeeCode) &&
                  string.Equals(teamMemberNumber, _hrApproverEmployeeCode, StringComparison.OrdinalIgnoreCase))),
            OrganizationId = Db.GetNullableInt64(reader, 5)?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ManagerId = Db.GetNullableInt64(reader, 6)?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            LocalAuthEnabled = reader.GetBoolean(7),
            PasswordEnrollmentRequired = reader.GetBoolean(8),
            Department = Db.GetNullableString(reader, 9),
            LineManagerName = Db.GetNullableString(reader, 10),
            TeamMemberNumber = Db.GetNullableString(reader, 11),
        };
    }
}
