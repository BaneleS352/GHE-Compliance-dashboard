using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Npgsql;

namespace Backend.Services;

/// <summary>Creates the local organization from the authoritative HIS company
/// name. Existing organization IDs and historical declaration references are
/// retained; new records use a deterministic short code derived from the name.
/// </summary>
public static partial class HisOrganizationService
{
    public static async Task<long> ResolveOrCreateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string companyName,
        CancellationToken cancellationToken)
    {
        var name = companyName.Trim();
        if (name.Length == 0)
        {
            throw new ArgumentException("HIS company name is required.", nameof(companyName));
        }

        var existingId = await FindAsync(connection, transaction, name, cancellationToken);
        if (existingId is not null)
        {
            return existingId.Value;
        }

        var normalized = name.Normalize(NormalizationForm.FormD);
        var ascii = Diacritics().Replace(normalized, "");
        var baseCode = Separators().Replace(ascii, "-").Trim('-').ToUpperInvariant();
        if (baseCode.Length == 0)
        {
            baseCode = "COMPANY";
        }

        if (baseCode.Length > 40)
        {
            baseCode = baseCode[..40].TrimEnd('-');
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name.ToUpperInvariant())))[..10];
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var shortCode = attempt == 0 && baseCode.Length <= 40
                ? baseCode
                : $"{baseCode[..Math.Min(baseCode.Length, 40)]}-{hash}{(attempt > 1 ? $"-{attempt}" : "")}";

            await using var create = new NpgsqlCommand(
                """
                INSERT INTO "Organization" (name, "shortCode", "createdAt", "updatedAt")
                VALUES ($1, $2, now(), now())
                ON CONFLICT DO NOTHING
                RETURNING id
                """, connection, transaction);
            create.Parameters.AddWithValue(name);
            create.Parameters.AddWithValue(shortCode);
            var createdId = await create.ExecuteScalarAsync(cancellationToken);
            if (createdId is long id)
            {
                return id;
            }

            existingId = await FindAsync(connection, transaction, name, cancellationToken);
            if (existingId is not null)
            {
                return existingId.Value;
            }
        }

        throw new InvalidOperationException("Could not create an organization for the HIS company name.");
    }

    private static async Task<long?> FindAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string name,
        CancellationToken cancellationToken)
    {
        await using var query = new NpgsqlCommand(
            """SELECT id FROM "Organization" WHERE lower(btrim(name)) = lower($1) ORDER BY id LIMIT 1""",
            connection,
            transaction);
        query.Parameters.AddWithValue(name);
        var value = await query.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? null : Convert.ToInt64(value);
    }

    [GeneratedRegex("[\\u0300-\\u036f]")]
    private static partial Regex Diacritics();

    [GeneratedRegex("[^A-Za-z0-9]+")]
    private static partial Regex Separators();
}
