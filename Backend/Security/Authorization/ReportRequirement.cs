using Microsoft.AspNetCore.Authorization;

namespace Backend.Security.Authorization;

public sealed record ReportRequirement : IAuthorizationRequirement
{
    public ReportRequirement(string operation)
    {
        Operation = operation;
    }

    public string Operation { get; }
}