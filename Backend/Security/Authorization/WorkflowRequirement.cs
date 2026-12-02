using Microsoft.AspNetCore.Authorization;

namespace Backend.Security.Authorization;

public sealed record WorkflowRequirement : IAuthorizationRequirement
{
    public WorkflowRequirement(string operation)
    {
        Operation = operation;
    }

    public string Operation { get; }
}