namespace Backend.Contracts;

public sealed record UserDto(
    long Id,
    string Name,
    string Email,
    string Role,
    bool IsActive,
    string? TeamMemberNumber,
    string? Department,
    string? Position,
    string? LineManager,
    string? OrganizationId,
    string? OrganizationName,
    string? ProviderSubject,
    string? ProviderIssuer,
    bool LocalAuthEnabled,
    bool PasswordEnrollmentRequired,
    string? StaffBranchCode,
    string? StaffEmploymentStatus,
    string? StaffEmploymentType,
    DateTime? StaffProfileSyncedAt,
    DateTime? StaffTerminationDate
);

public sealed record UserLookupScope
{
    public bool IsAdmin { get; set; }
    public bool IsGlobalTeamMember { get; set; }
    public long? OrganizationId { get; set; }
    public string? CurrentUserId { get; set; }
}