namespace Backend.Security;

public sealed record CurrentUser
{
    public long Id { get; init; }
    public string? Name { get; init; }
    public string? Email { get; init; }
    public string? Role { get; init; }
    public bool IsActive { get; init; }
    public bool IsAdmin { get; init; }
    public bool IsApprover { get; init; }
    public string? OrganizationId { get; init; }
    public string? Department { get; init; }
    public string? Position { get; init; }
    public string? TeamMemberNumber { get; init; }
    public string? ManagerId { get; init; }
    public string? LineManagerName { get; init; }
    public string? ProviderSubject { get; init; }
    public string? ProviderIssuer { get; init; }
    public bool LocalAuthEnabled { get; init; }
    public bool PasswordEnrollmentRequired { get; init; }
}
