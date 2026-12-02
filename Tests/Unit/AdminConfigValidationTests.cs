using Backend.Database;
using Backend.Services;
using Microsoft.Extensions.Configuration;

namespace Tests.Unit;

/// <summary>
/// System-config request validation (Node configSchema port): exact money
/// bounds/precision, medium ≤ high, bounded operational integers, and the
/// five-event notification-template requirement.
/// </summary>
[Category("Unit")]
public sealed class AdminConfigValidationTests
{
    [Test]
    public void Money_validation_rejects_out_of_bounds_values()
    {
        var negative = Assert.Throws<DomainException>(() =>
            AdminConfigService.ValidateMoney(-1m, "highValueThreshold"));
        Assert.That(negative!.ErrorCode, Is.EqualTo("money_out_of_range"));

        var overMax = Assert.Throws<DomainException>(() =>
            AdminConfigService.ValidateMoney(10_000_001m, "highValueThreshold"));
        Assert.That(overMax!.ErrorCode, Is.EqualTo("money_out_of_range"));

        var imprecise = Assert.Throws<DomainException>(() =>
            AdminConfigService.ValidateMoney(1000.999m, "highValueThreshold"));
        Assert.That(imprecise!.ErrorCode, Is.EqualTo("money_precision"));
    }

    [TestCase(0)]
    [TestCase(0.01)]
    [TestCase(10_000_000)]
    [TestCase(1234.56)]
    public void Money_validation_accepts_in_range_cent_precision(decimal value)
    {
        Assert.DoesNotThrow(() => AdminConfigService.ValidateMoney(value, "highValueThreshold"));
    }

    private static string Templates(object value) =>
        System.Text.Json.JsonSerializer.Serialize(value);

    [Test]
    public void Notification_templates_require_all_five_events()
    {
        var valid = Templates(new Dictionary<string, object>
        {
            ["managerApproval"] = new { subject = "s", body = "b" },
            ["hrApproval"] = new { subject = "s", body = "b" },
            ["declarationReturned"] = new { subject = "s", body = "b" },
            ["declarationDeclined"] = new { subject = "s", body = "b" },
            ["declarationApproved"] = new { subject = "s", body = "b" },
        });
        Assert.DoesNotThrow(() => AdminConfigService.ValidateNotificationTemplates(valid));
    }

    [Test]
    public void Notification_templates_reject_missing_events()
    {
        var missingOne = Templates(new Dictionary<string, object>
        {
            ["managerApproval"] = new { subject = "s", body = "b" },
            ["hrApproval"] = new { subject = "s", body = "b" },
            ["declarationReturned"] = new { subject = "s", body = "b" },
            ["declarationDeclined"] = new { subject = "s", body = "b" },
        });
        var failure = Assert.ThrowsAsync<DomainException>(async () =>
            await Task.Run(() => AdminConfigService.ValidateNotificationTemplates(missingOne)));
        Assert.That(failure!.ErrorCode, Is.EqualTo("invalid_templates"));
    }

    [Test]
    public void Notification_templates_reject_empty_subject_or_body()
    {
        var emptySubject = Templates(new Dictionary<string, object>
        {
            ["managerApproval"] = new { subject = "", body = "b" },
            ["hrApproval"] = new { subject = "s", body = "b" },
            ["declarationReturned"] = new { subject = "s", body = "b" },
            ["declarationDeclined"] = new { subject = "s", body = "b" },
            ["declarationApproved"] = new { subject = "s", body = "b" },
        });
        Assert.ThrowsAsync<DomainException>(async () =>
            await Task.Run(() => AdminConfigService.ValidateNotificationTemplates(emptySubject)));
    }

    [TestCase("not json")]
    [TestCase("[]")]
    [TestCase("{}")]
    public void Notification_templates_reject_unparseable_or_incomplete_payloads(string payload)
    {
        Assert.ThrowsAsync<DomainException>(async () =>
            await Task.Run(() => AdminConfigService.ValidateNotificationTemplates(payload)));
    }
}
