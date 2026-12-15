using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace Backend.Services;

/// <summary>
/// Validated mapping from the HIS legal company name to the local organization
/// short code. The legacy <c>STAFF_BRANCH_ORG_MAP</c> key remains a fallback
/// for existing deployments, but its map keys now represent company names.
/// Values are never logged; diagnostics use fixed reason codes only.
/// </summary>
public static class StaffOrganizationMap
{
    public const string SettingName = Configuration.AppSettings.StaffCompanyOrgMap;
    public const string LegacySettingName = Configuration.AppSettings.StaffBranchOrgMapLegacy;

    public static string? ConfigurationValue(IConfiguration configuration)
    {
        var companyMap = configuration[SettingName];
        return !string.IsNullOrWhiteSpace(companyMap)
            ? companyMap
            : configuration[LegacySettingName];
    }

    private static readonly IReadOnlyDictionary<string, string> Empty =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyDictionary<string, string> Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Empty;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(raw);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"{SettingName} must be a JSON object of company names to organization short codes.");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException($"{SettingName} must be a JSON object of company names to organization short codes.");
            }

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var company = property.Name.Trim();
                var shortCode = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString()?.Trim()
                    : null;
                if (company.Length == 0 || string.IsNullOrEmpty(shortCode))
                {
                    throw new InvalidOperationException($"{SettingName} contains an empty company name or organization short code.");
                }

                map[company] = shortCode;
            }

            return map;
        }
    }

    /// <summary>Short code for a HIS legal company name, or null when unmapped.</summary>
    public static string? ShortCodeFor(IReadOnlyDictionary<string, string> map, string companyName) =>
        map.TryGetValue(companyName.Trim(), out var shortCode) ? shortCode : null;
}
