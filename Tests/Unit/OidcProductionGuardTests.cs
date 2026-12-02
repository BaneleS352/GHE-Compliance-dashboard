using Backend.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Tests.Unit;

/// <summary>
/// Host posture from `production-posture.test.ts`: the local employee
/// password/OTP flow is rejected at startup in Production, and OIDC options
/// fail closed when incomplete.
/// </summary>
[Category("Unit")]
public sealed class OidcProductionGuardTests
{
    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();

    private static IHostEnvironment Environment(string name) => new FixedEnvironment(name);

    private static Dictionary<string, string?> ValidOidc() => new()
    {
        ["OIDC_AUTHORITY"] = "https://login.example.com/ghe",
        ["OIDC_AUDIENCE"] = "api://ghe",
        ["OIDC_ALLOWED_CLIENT_IDS"] = "spa-client",
        ["OIDC_REQUIRED_SCOPE"] = "access_as_user",
    };

    [Test]
    public void Production_rejects_enabled_local_auth()
    {
        var configuration = Config(new Dictionary<string, string?>(ValidOidc())
        {
            ["LOCAL_AUTH_ENABLED"] = "true",
        });

        var failure = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddGheOidcBearer(configuration, Environment("Production")));

        Assert.That(failure.Message, Does.Contain("LOCAL_AUTH_ENABLED"));
        Assert.That(failure.Message, Does.Contain("Production"));
    }

    [Test]
    public void Nonproduction_may_enable_local_auth()
    {
        var configuration = Config(new Dictionary<string, string?>(ValidOidc())
        {
            ["LOCAL_AUTH_ENABLED"] = "true",
        });

        var services = new ServiceCollection().AddGheOidcBearer(configuration, Environment("Development"));
        Assert.That(services, Is.Not.Null);
    }

    [Test]
    public void Missing_required_oidc_settings_fail_closed()
    {
        var configuration = Config(new Dictionary<string, string?>
        {
            ["OIDC_AUDIENCE"] = "api://ghe",
        });

        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddGheOidcBearer(configuration, Environment("Production")));
    }

    [Test]
    public void Plain_http_authority_is_rejected_outside_loopback_development()
    {
        var configuration = Config(new Dictionary<string, string?>(ValidOidc())
        {
            ["OIDC_AUTHORITY"] = "http://identity.example.com/ghe",
        });

        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddGheOidcBearer(configuration, Environment("Production")));
    }

    private sealed class FixedEnvironment(string name) : IHostEnvironment
    {
        public string ApplicationName { get; set; } = "GHE.Tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public string EnvironmentName { get; set; } = name;
    }
}
