using Microsoft.AspNetCore.Authorization;

namespace Backend.Security.Authorization;

public sealed record DeclarationRequirement : IAuthorizationRequirement
{
    public DeclarationRequirement(string operation)
    {
        Operation = operation;
    }

    public string Operation { get; }
}