using Backend.Hosting;
using Microsoft.Extensions.Configuration;

namespace Tests.Unit;

[Category("Unit")]
public sealed class SmtpConfigurationTests
{
    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [Test]
    public void Implicit_tls_is_rejected()
    {
        var secure = Assert.Throws<InvalidOperationException>(
            () => SmtpConfiguration.Validate(Config(new() { ["SMTP_SECURE"] = "true" })));
        var port = Assert.Throws<InvalidOperationException>(
            () => SmtpConfiguration.Validate(Config(new() { ["SMTP_PORT"] = "465" })));
        Assert.Multiple(() =>
        {
            Assert.That(secure!.Message, Does.Contain("SMTP_SECURE"));
            Assert.That(port!.Message, Does.Contain("SMTP_PORT"));
        });
    }

    [Test]
    public void Unpaired_credentials_are_rejected_when_a_relay_is_configured()
    {
        var failure = Assert.Throws<InvalidOperationException>(() => SmtpConfiguration.Validate(Config(new()
        {
            ["SMTP_HOST"] = "127.0.0.1",
            ["SMTP_FROM"] = "ghe@example.test",
            ["SMTP_USERNAME"] = "user-without-password",
        })));
        Assert.That(failure.Message, Does.Contain("SMTP_USERNAME"));
    }

    [Test]
    public void A_relay_with_starttls_and_paired_credentials_is_accepted()
    {
        Assert.DoesNotThrow(() => SmtpConfiguration.Validate(Config(new()
        {
            ["SMTP_HOST"] = "127.0.0.1",
            ["SMTP_PORT"] = "587",
            ["SMTP_FROM"] = "ghe@example.test",
            ["SMTP_USERNAME"] = "user",
            ["SMTP_PASSWORD"] = "secret",
        })));
    }

    [Test]
    public void No_relay_means_email_stays_disabled()
    {
        Assert.DoesNotThrow(() => SmtpConfiguration.Validate(Config(new())));
        Assert.DoesNotThrow(() => SmtpConfiguration.Validate(Config(new() { ["SMTP_HOST"] = "127.0.0.1" })));
    }
}
