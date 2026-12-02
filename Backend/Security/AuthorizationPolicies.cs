using Microsoft.AspNetCore.Authorization;

namespace Backend.Security;

public static class AuthorizationPolicies
{
    public const string AdminRole = "Administrator";
    public const string ApproverRole = "Approver";
    public const string TeamMemberRole = "Team Member";

    public const string DeclarationPolicy = "GheDeclaration";
    public const string WorkflowPolicy = "GheWorkflow";
    public const string ReportPolicy = "GheReport";
    public const string FilePolicy = "GheFile";

    public static class Declaration
    {
        public const string AdminOrApprover = PolicyName("Admin,Approver");
        public const string OwnerOrAdmin = PolicyName("OwnerOrAdmin");
        public const string AdminOrOwner = PolicyName("AdminOrOwner");
    }

    public static class Workflow
    {
        public const string AdminOrOwnerOrAssignee = PolicyName("Admin,Owner,Assignee");
        public const string AdminOrManager = PolicyName("Admin,Manager");
    }

    public static class Report
    {
        public const string AdminOrApprover = PolicyName("Admin,Approver");
    }

    private static string PolicyName(params string[] roles)
    {
        var combined = string.Join(",", roles);
        return $"Ghe_{combined.Replace(",", "_")}";
    }
}
