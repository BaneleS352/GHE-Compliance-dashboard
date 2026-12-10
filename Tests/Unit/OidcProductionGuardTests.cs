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

    [TestCase("<scope>", TestName = "Placeholder_required_scope_is_rejected")]
    [TestCase("your-scope", TestName = "Example_required_scope_is_rejected")]
    [TestCase("scope with spaces", TestName = "Malformed_required_scope_is_rejected")]
    public void Invalid_required_scope_is_rejected(string scope)
    {
        var configuration = Config(new Dictionary<string, string?>(ValidOidc())
        {
            ["OIDC_REQUIRED_SCOPE"] = scope,
        });

        var failure = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddGheOidcBearer(configuration, Environment("Development")));
        Assert.That(failure.Message, Does.Contain("OIDC_REQUIRED_SCOPE"));
    }

    [Test]
    public void Placeholder_audience_and_client_ids_are_rejected()
    {
        var placeholderAudience = Config(new Dictionary<string, string?>(ValidOidc())
        {
            ["OIDC_AUDIENCE"] = "your-api-audience",
        });
        var placeholderClient = Config(new Dictionary<string, string?>(ValidOidc())
        {
            ["OIDC_ALLOWED_CLIENT_IDS"] = "spa-client,replace-with-client",
        });

        var audienceFailure = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddGheOidcBearer(placeholderAudience, Environment("Development")));
        var clientFailure = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddGheOidcBearer(placeholderClient, Environment("Development")));
        Assert.Multiple(() =>
        {
            Assert.That(audienceFailure!.Message, Does.Contain("OIDC_AUDIENCE"));
            Assert.That(clientFailure!.Message, Does.Contain("OIDC_ALLOWED_CLIENT_IDS"));
        });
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
