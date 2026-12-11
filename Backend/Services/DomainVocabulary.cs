namespace Backend.Services;

/// <summary>
/// Domain value vocabularies shared by services, SQL checks, and the SPA.
/// The authoritative cross-language contract is
/// <c>contracts/domain-vocabulary.json</c>; <c>DomainVocabularyContractTests</c>
/// fails when these constants, the database CHECK constraints, or the TS
/// constants drift from it (docs/SINGLE-SOURCE-OF-TRUTH-AUDIT.md F4-F6/F12).
/// Roles stay in <see cref="Backend.Security.UserAccessPolicy"/>.
/// </summary>
public static class DeclarationStatus
{
    public const string Draft = "Draft";
    public const string Pending = "Pending";
    public const string Approved = "Approved";
    public const string Declined = "Declined";
    public const string Escalated = "Escalated";
    public const string Returned = "Returned";

    public static readonly string[] All = [Draft, Pending, Approved, Declined, Escalated, Returned];
}

public static class DeclarationType
{
    public const string Gift = "Gift";
    public const string Hospitality = "Hospitality";
    public const string Entertainment = "Entertainment";

    public static readonly string[] All = [Gift, Hospitality, Entertainment];
}

/// <summary>Workflow step row status (lower-case, database-enforced).</summary>
public static class WorkflowStepStatus
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Declined = "declined";
    public const string Returned = "returned";
    public const string Skipped = "skipped";

    public static readonly string[] All = [Pending, Approved, Declined, Returned, Skipped];
}
