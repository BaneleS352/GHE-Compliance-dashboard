using Microsoft.Extensions.Primitives;

namespace Backend.Services;

/// <summary>
/// Minimal environment-backed configuration view used by services that need
/// feature flags (email delivery). Secrets are read from the environment at
/// the deployment boundary, never from appsettings.
/// </summary>
public sealed class EnvConfiguration : Microsoft.Extensions.Configuration.IConfiguration
{
    private readonly CancellationChangeToken _reloadToken =
        new(new CancellationToken(canceled: true));

    public string? this[string key]
    {
        get => Environment.GetEnvironmentVariable(key);
        set => throw new NotSupportedException();
    }

    public Microsoft.Extensions.Primitives.IChangeToken GetReloadToken() => _reloadToken;

    public IEnumerable<Microsoft.Extensions.Configuration.IConfigurationSection> GetChildren() => [];

    public Microsoft.Extensions.Configuration.IConfigurationSection GetSection(string key) =>
        throw new NotSupportedException();
}
