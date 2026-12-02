using System.Text.RegularExpressions;
using Backend.Database;
using Backend.Security;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// Strips all HTML markup from user-supplied strings — the C# counterpart of
/// Node's `xss(value, { whiteList: {}, stripIgnoreTag: true })`. Input is
/// never trusted for content handling.
/// </summary>
public static partial class Sanitizer
{
    [GeneratedRegex("<[^>]*>", RegexOptions.Compiled)]
    private static partial Regex TagPattern();

    public static string Strip(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        var withoutTags = TagPattern().Replace(value, string.Empty);
        return System.Net.WebUtility.HtmlDecode(withoutTags);
    }

    public static string? StripNullable(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var stripped = Strip(value);
        return stripped.Length == 0 ? null : stripped;
    }

    /// <summary>Bounded search text: trimmed and capped (Node slices to 100).</summary>
    public static string BoundedSearch(string? value) =>
        value?.Trim() is { Length: > 0 } trimmed
            ? trimmed[..Math.Min(trimmed.Length, 100)]
            : string.Empty;
}

/// <summary>
/// Pure priority derivation from configured exact-money thresholds. Workflow
/// routing is handled separately and uses only the high threshold.
/// </summary>
public static class DeclarationPriorityPolicy
{
    public const string Low = "Low";
    public const string Medium = "Medium";
    public const string High = "High";

    public static string ForValue(decimal value, decimal highValueThreshold, decimal mediumValueThreshold)
    {
        if (value >= highValueThreshold)
        {
            return High;
        }

        return value >= mediumValueThreshold ? Medium : Low;
    }
}

/// <summary>
/// Access predicates ported from <c>services/declarationAccess.ts</c>.
/// `isOutsideOrganizationScope` is deliberately narrower than a universal
/// tenant-deny rule: it denies a mismatch only when both caller and record
/// have non-null organization IDs and the caller is not an admin. Null/global
/// cases therefore need explicit parity tests before changing semantics.
/// </summary>
public static class DeclarationAccessPolicy
{
    public static bool IsOutsideOrganizationScope(
        Backend.Security.CurrentUser caller, long? declarationOrganizationId)
    {
        if (UserAccessPolicy.IsAdmin(caller))
        {
            return false;
        }

        if (caller.OrganizationId is null || declarationOrganizationId is null)
        {
            return false;
        }

        return declarationOrganizationId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
            != caller.OrganizationId;
    }

    /// <summary>Snapshot-based department restriction for line-manager
    /// direct-ID access. Department comes from the immutable snapshot.</summary>
    public static bool IsCrossDepartmentLineManager(
        Backend.Security.CurrentUser caller, string? snapshotDepartment)
    {
        return UserAccessPolicy.IsApprover(caller) &&
            string.Equals(caller.Position, "Line Manager", StringComparison.Ordinal) &&
            !string.IsNullOrEmpty(caller.Department) &&
            !string.Equals(snapshotDepartment, caller.Department, StringComparison.Ordinal);
    }
}
