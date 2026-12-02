using Backend.Services;

namespace Tests.Unit;

/// <summary>
/// Opaque `azurite:<32-hex>` reference validation (migration 0018/0021
/// boundary): only this format is accepted for application blob operations.
/// </summary>
[Category("Unit")]
public sealed class AttachmentReferenceTests
{
    private static string ValidReference() =>
        "azurite:" + new string('a', 32);

    [Test]
    public void Valid_azurite_reference_is_accepted()
    {
        Assert.That(AttachmentCleanupQueue.IsAzuriteReference(ValidReference()), Is.True);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("https://account.blob.core.windows.net/container/blob")]
    [TestCase("azurite:")]
    [TestCase("/var/lib/uploads/legacy-file.pdf")]
    [TestCase("azurite:tooshort")]
    public void Non_azurite_references_are_rejected(string? reference)
    {
        Assert.That(AttachmentCleanupQueue.IsAzuriteReference(reference), Is.False);
    }

    [Test]
    public void Wrong_length_key_is_rejected()
    {
        Assert.That(AttachmentCleanupQueue.IsAzuriteReference("azurite:" + new string('a', 31)), Is.False);
        Assert.That(AttachmentCleanupQueue.IsAzuriteReference("azurite:" + new string('a', 33)), Is.False);
    }

    [Test]
    public void Non_hex_key_is_rejected()
    {
        Assert.That(AttachmentCleanupQueue.IsAzuriteReference("azurite:" + new string('g', 32)), Is.False);
    }

    [Test]
    public void Hex_digits_are_accepted_in_either_case()
    {
        Assert.That(AttachmentCleanupQueue.IsAzuriteReference("azurite:" + new string('A', 16) + new string('f', 16)), Is.True);
    }
}
