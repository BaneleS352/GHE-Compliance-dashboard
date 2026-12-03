using Backend.Database;
using Backend.Security;
using Npgsql;

namespace Backend.Services;

public sealed class UserLookupService : IUserLookup
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly string _expectedIssuer;

    public UserLookupService(NpgsqlDataSource dataSource, IConfiguration configuration)
    {
        _dataSource = dataSource;
        // Local permissions bind to the persisted issuer AND subject; email
        // and role claims are never the authority (plan §Stage 1 item 5).
        _expectedIssuer = configuration["OIDC_ISSUER"] ?? configuration["OIDC_AUTHORITY"]
            ?? throw new InvalidOperationException("OIDC issuer configuration is required.");
    }

    public async Task<CurrentUser?> ResolveByProviderSubjectAsync(
        string providerSubject, CancellationToken cancellationToken = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        const string sql = """
            SELECT u.id, u.name, u.email, u.role, u."isActive",
                   u."organizationId", u."managerId",
                   u."localAuthEnabled", u."passwordEnrollmentRequired",
                   d.name AS departmentName, m.name AS managerName
            FROM "User" u
            LEFT JOIN "Department" d ON d.id = u."departmentId"
            LEFT JOIN "User" m ON m.id = u."managerId"
            WHERE u."providerSubject" = $1 AND u."providerIssuer" = $2
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue(providerSubject);
        cmd.Parameters.AddWithValue(_expectedIssuer);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new CurrentUser
        {
            Id = reader.GetInt64(0),
            Name = reader.GetString(1),
            Email = reader.GetString(2),
            Role = reader.GetString(3),
            IsActive = reader.GetBoolean(4),
            IsAdmin = reader.GetBoolean(4) && reader.GetString(3) == UserAccessPolicy.AdminRole,
            OrganizationId = Db.GetNullableInt64(reader, 5)?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ManagerId = Db.GetNullableInt64(reader, 6)?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            LocalAuthEnabled = reader.GetBoolean(7),
            PasswordEnrollmentRequired = reader.GetBoolean(8),
            Department = Db.GetNullableString(reader, 9),
            LineManagerName = Db.GetNullableString(reader, 10),
        };
    }
}
