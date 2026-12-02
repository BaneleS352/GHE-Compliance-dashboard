using Microsoft.AspNetCore.Authorization;

namespace Backend.Security.Authorization;

public sealed record FileRequirement : IAuthorizationRequirement
{
    public FileRequirement(string operation)
    {
        Operation = operation;
    }

    public string Operation { get; }
}