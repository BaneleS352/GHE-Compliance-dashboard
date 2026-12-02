using System.Security.Cryptography;
using System.Text;
using Backend.Services;

namespace Tests.Unit;

/// <summary>
/// Stable dedupe-key derivation: identical inputs produce identical keys so
/// PostgreSQL's unique outbox constraint prevents duplicate mail, and
/// different events/steps/recipients never collide.
/// </summary>
[Category("Unit")]
public sealed class NotificationDedupeKeyTests
{
    private static string ExpectedSha256(string input) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();

    [Test]
    public void Key_is_sha256_of_event_declaration_step_recipient()
    {
        var key = NotificationService.NotificationDedupeKey("managerApproval", "GHE-2026-000001", 42, 7);
        Assert.That(key, Is.EqualTo(ExpectedSha256("managerApproval:GHE-2026-000001:42:7")));
    }

    [Test]
    public void Key_is_stable_across_calls()
    {
        var first = NotificationService.NotificationDedupeKey("hrApproval", "GHE-2026-000002", 11, 3);
        var second = NotificationService.NotificationDedupeKey("hrApproval", "GHE-2026-000002", 11, 3);
        Assert.That(first, Is.EqualTo(second));
    }

    [Test]
    public void Different_steps_or_recipients_produce_distinct_keys()
    {
        var baseKey = NotificationService.NotificationDedupeKey("managerApproval", "GHE-2026-000003", 100, 5);
        var otherStep = NotificationService.NotificationDedupeKey("managerApproval", "GHE-2026-000003", 101, 5);
        var otherRecipient = NotificationService.NotificationDedupeKey("managerApproval", "GHE-2026-000003", 100, 6);
        var otherEvent = NotificationService.NotificationDedupeKey("hrApproval", "GHE-2026-000003", 100, 5);

        Assert.Multiple(() =>
        {
            Assert.That(otherStep, Is.Not.EqualTo(baseKey));
            Assert.That(otherRecipient, Is.Not.EqualTo(baseKey));
            Assert.That(otherEvent, Is.Not.EqualTo(baseKey));
        });
    }

    [Test]
    public void Key_is_lowercase_hex_of_64_characters()
    {
        var key = NotificationService.NotificationDedupeKey("declarationReturned", "GHE-2026-000004", 9, 1);
        Assert.That(key, Does.Match("^[0-9a-f]{64}$"));
    }

    [Test]
    public void Event_constants_match_the_template_vocabulary()
    {
        // The five configured event templates (SystemConfig contract).
        Assert.Multiple(() =>
        {
            Assert.That(NotificationService.EventManagerApproval, Is.EqualTo("managerApproval"));
            Assert.That(NotificationService.EventHrApproval, Is.EqualTo("hrApproval"));
            Assert.That(NotificationService.EventDeclarationReturned, Is.EqualTo("declarationReturned"));
            Assert.That(NotificationService.EventDeclarationDeclined, Is.EqualTo("declarationDeclined"));
            Assert.That(NotificationService.EventDeclarationApproved, Is.EqualTo("declarationApproved"));
        });
    }
}
