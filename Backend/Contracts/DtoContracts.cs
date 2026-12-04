namespace Backend.Contracts;

public sealed record OrganizationDto(long Id, string Name, string ShortCode);

public sealed record ManagerDto(
    long Id,
    string Name,
    string Email,
    string? Position,
    string? Department,
    string? OrganizationId);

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
    DateTime? StaffTerminationDate);

public sealed record AuthMeResponse(
    long Id,
    string Name,
    string Email,
    string Role,
    bool IsActive,
    string? TeamMemberNumber,
    string? Department,
    string? Position,
    string? LineManager,
    long? ManagerId,
    string? OrganizationId,
    string? StaffBranchCode,
    string? EmploymentStatus,
    string? EmploymentType,
    DateTime? StaffProfileSyncedAt,
    DateTime? StaffTerminationDate,
    bool LocalAuthEnabled,
    bool PasswordEnrollmentRequired);

public sealed record LocalAuthChallengeResponse(
    string ChallengeId,
    DateTime ExpiresAt,
    string? MaskedEmail);

public sealed record LocalAuthTokenResponse(
    string Token,
    bool RequiresEnrollment);

public sealed record LocalAuthResultResponse(
    string Token,
    bool RequiresEnrollment);
