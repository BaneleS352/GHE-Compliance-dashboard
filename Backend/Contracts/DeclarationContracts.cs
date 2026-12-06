using System.Text.Json.Serialization;

namespace Backend.Contracts;

// ---------- Declaration response ----------
// Field map is the port of Node `declarationResponse` (services/
// workflowService.ts): snapshot values win over current profile values.

public sealed record DeclarationFileDto(
    long Id,
    string Name,
    long Size,
    string Type,
    string Url,
    DateTime UploadedAt);

public sealed record DeclarationResponse(
    string Id,
    string Employee,
    long? EmployeeId,
    string TeamMemberNumber,
    string LineManager,
    string Position,
    string Department,
    string? Company,
    string? Team,
    string Type,
    string Counterparty,
    decimal Value,
    string Submitted,
    string Approver,
    long? ApproverId,
    string Status,
    string Priority,
    string Description,
    string Relationship,
    string ReceivedGiven,
    string From,
    string ContactPerson,
    string BiddingProcess,
    string? ContractNegotiation,
    string Occasion,
    string Date,
    string Instances,
    string PublicOfficial,
    string? Substantiation,
    IReadOnlyList<DeclarationFileDto> Files,
    long? OrganizationId);

/// <summary>Workflow timeline step — full shape (Node `WorkflowStep`).</summary>
public sealed record WorkflowStepDto(
    int Order,
    string Role,
    long? Assignee,
    string AssigneeName,
    string Label,
    string Status,
    string? Decision,
    string? ApprovedAt,
    string Notes,
    string? DecidedAt,
    long? DecidedById,
    string? DecidedByName);

/// <summary>Reduced step shape for declaration detail reads by roles other
/// than admin/approver: no assignee/decider identity fields.</summary>
public sealed record WorkflowStepMaskedDto(
    int Order,
    string Role,
    string Label,
    string Status,
    string? Decision,
    string Notes,
    string? DecidedAt);

public sealed record DeclarationDetailResponse(
    DeclarationResponse Declaration,
    IReadOnlyList<object> WorkflowSteps);

// ---------- Audit ----------

public sealed record DeclarationAuditEventDto(
    long Id,
    string Action,
    IReadOnlyList<string> ChangedFields,
    System.Text.Json.JsonElement? OldValues,
    System.Text.Json.JsonElement? NewValues,
    long? ActorUserId,
    string? ActorName,
    DateTime CreatedAt);

// ---------- Create / update requests ----------

public sealed record CreateDeclarationRequest(
    string Employee,
    // The SPA sends the declarer key as a JSON number (Node's `numericId`
    // union accepted both number and numeric string); binding must too.
    [property: JsonConverter(typeof(NumericIdStringJsonConverter))] string EmployeeId,
    string TeamMemberNumber,
    string LineManager,
    string Position,
    string Department,
    string? Company,
    string? Team,
    string Type,
    string Counterparty,
    decimal Value,
    string Submitted,
    string? Approver,
    [property: JsonConverter(typeof(NumericIdStringJsonConverter))] string? ApproverId,
    string Priority,
    string Description,
    string Relationship,
    string ReceivedGiven,
    string From,
    string ContactPerson,
    string BiddingProcess,
    string? ContractNegotiation,
    string Occasion,
    string Date,
    string Instances,
    string PublicOfficial,
    string? Substantiation,
    [property: JsonConverter(typeof(NumericIdStringJsonConverter))] string? OrganizationId);

// ---------- Stats ----------

public sealed record DeclarationStatsKpis(
    long Total,
    long Pending,
    long Approved,
    long Declined,
    long Returned,
    long Escalated,
    decimal TotalValue);

public sealed record ComplianceTrendPoint(string Month, long Approved, long Declined);

public sealed record TypeBreakdownItem(string Name, long Value);

public sealed record DeclarationStatsResponse(
    DeclarationStatsKpis Kpis,
    IReadOnlyList<ComplianceTrendPoint> ComplianceTrend,
    IReadOnlyList<TypeBreakdownItem> TypeBreakdown);

// ---------- Submit / status ----------

public sealed record SubmitDeclarationResponse(DeclarationResponse Declaration);

public sealed record OverrideStatusRequest(string Status);

/// <summary>Partial edit body (PUT /api/declarations/:id). `value` binds as a
/// raw JSON element so an explicit 0 edit stays distinct from an absent
/// field; explicit nulls on optional fields clear them.</summary>
public sealed record UpdateDeclarationRequest(
    System.Text.Json.JsonElement? Value,
    string? Type,
    string? Counterparty,
    string? Submitted,
    [property: JsonConverter(typeof(NumericIdStringJsonConverter))] string? ApproverId,
    // Optional: partial PUT bodies omit priority; the server re-derives it from
    // value exactly like Node (declarations.ts putSchema/updateData).
    string? Priority,
    string? Description,
    string? Relationship,
    string? ReceivedGiven,
    string? From,
    string? ContactPerson,
    string? BiddingProcess,
    string? ContractNegotiation,
    string? Occasion,
    string? Date,
    string? Instances,
    string? PublicOfficial,
    string? Substantiation,
    [property: JsonConverter(typeof(NumericIdStringJsonConverter))] string? OrganizationId,
    // Admin-only pre-submit snapshot manager display-name correction.
    string? LineManager);
