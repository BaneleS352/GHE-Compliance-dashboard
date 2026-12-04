namespace Backend.Contracts;

// ---------- Admin dashboard ----------

public sealed record AdminDashboardResponse(
    long TotalUsers,
    long TotalDeclarations,
    long TotalWorkflowRules,
    decimal HighValueThreshold);

// ---------- System configuration ----------

public sealed record SystemConfigDto(
    decimal HighValueThreshold,
    decimal MediumValueThreshold,
    int SlaEscalationDays,
    int MaxDeclarationsPerCounterparty,
    decimal MaximumValue,
    string EmailTemplate,
    string NotificationTemplates);

public sealed record SystemConfigPublicDto(
    decimal HighValueThreshold,
    decimal MediumValueThreshold,
    decimal MaximumValue,
    int SlaEscalationDays);

public sealed record UpdateSystemConfigRequest(
    decimal HighValueThreshold,
    decimal MediumValueThreshold,
    int SlaEscalationDays,
    int MaxDeclarationsPerCounterparty,
    // Node schema: optional, defaults to 1,000,000 when omitted.
    decimal? MaximumValue,
    string EmailTemplate,
    string? NotificationTemplates);

// ---------- Approval options ----------

public sealed record ApprovalOptionDto(string Id, string Value, string Label);

public sealed record ApprovalOptionUpsertRequest(string Id, string Value, string Label);

public sealed record ApprovalOptionUpdateRequest(string Value, string Label);

public sealed record MessageResponse(string Message);

// ---------- Dropdowns ----------
// Shape mirrors Node DOMAIN_DROPDOWNS + sorted Department names.

public sealed record DropdownsDto(
    IReadOnlyList<string> Departments,
    IReadOnlyList<string> Categories,
    IReadOnlyList<string> Occasions,
    IReadOnlyList<string> ReceivedGiven,
    IReadOnlyList<string> BiddingProcess,
    IReadOnlyList<string> PublicOfficial,
    IReadOnlyList<string> Relationships,
    IReadOnlyList<string> PartyTypes);

// ---------- Admin users ----------

public sealed record AdminUserDto(
    long Id,
    string Name,
    string Email,
    string Role,
    bool IsActive,
    string TeamMemberNumber,
    string Department,
    string Position,
    string LineManager,
    long? OrganizationId);

public sealed record CreateUserRequest(
    string Name,
    string Email,
    string Role,
    string? Department,
    string? TeamMemberNumber,
    string? Position,
    // Manager reference accepts a numeric user id (number or numeric string)
    // or a display name; explicit null clears. Bound as a raw JSON element to
    // preserve the Node union input shape.
    System.Text.Json.JsonElement? LineManager,
    long? OrganizationId);

public sealed record UpdateUserRequest(
    string? Name,
    string? Email,
    string? Role,
    bool? IsActive,
    string? Department,
    string? TeamMemberNumber,
    string? Position,
    // Manager and organization references bind as raw JSON elements so an
    // explicit null ("clear") stays distinct from an absent property.
    System.Text.Json.JsonElement? LineManager,
    System.Text.Json.JsonElement? OrganizationId);

public sealed record IdentityLinkRequest(string ProviderSubject, string EvidenceReference);
