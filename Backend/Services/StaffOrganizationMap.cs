using System.Text.Json;

namespace Backend.Services;

/// <summary>
/// Validated <c>STAFF_BRANCH_ORG_MAP</c>: HIS branch name to local
/// organization short code. One parser is shared by profile sync and local
/// employee provisioning so both resolve the same organization. Values are
/// never logged; diagnostics use fixed reason codes only.
/// </summary>
public static class StaffOrganizationMap
{
    public const string SettingName = Configuration.AppSettings.StaffBranchOrgMap;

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
            throw new InvalidOperationException($"{SettingName} must be a JSON object of branch names to organization short codes.");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException($"{SettingName} must be a JSON object of branch names to organization short codes.");
            }

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var branch = property.Name.Trim();
                var shortCode = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString()?.Trim()
                    : null;
                if (branch.Length == 0 || string.IsNullOrEmpty(shortCode))
                {
                    throw new InvalidOperationException($"{SettingName} contains an empty branch or organization short code.");
                }

                map[branch] = shortCode;
            }

            return map;
        }
    }

    /// <summary>Short code for a HIS branch name, or null when unmapped.</summary>
    public static string? ShortCodeFor(IReadOnlyDictionary<string, string> map, string branchName) =>
        map.TryGetValue(branchName.Trim(), out var shortCode) ? shortCode : null;
}
