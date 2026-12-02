using Backend.Services;

namespace Tests.Unit;

/// <summary>
/// Content-signature validation for the upload allow-list (documented
/// hardening over Node's extension/MIME-only check, plan §Phase 8).
/// </summary>
[Category("Unit")]
public sealed class FileSignatureValidatorTests
{
    private static readonly byte[] Pdf = [0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E];
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00];
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00];
    private static readonly byte[] Webp =
    [
        0x52, 0x49, 0x46, 0x46, 0x00, 0x00, 0x00, 0x00,
        0x57, 0x45, 0x42, 0x50, 0x00,
    ];
    private static readonly byte[] Zip = [0x50, 0x4B, 0x03, 0x04, 0x14];
    private static readonly byte[] Text = [0x68, 0x65, 0x6C, 0x6C, 0x6F];

    [TestCase(".pdf", new byte[0])]
    public void Known_signatures_match_their_extension(string extension, byte[] _)
    {
        Assert.Multiple(() =>
        {
            Assert.That(FileSignatureValidator.Matches(".pdf", Pdf), Is.True);
            Assert.That(FileSignatureValidator.Matches(".png", Png), Is.True);
            Assert.That(FileSignatureValidator.Matches(".jpg", Jpeg), Is.True);
            Assert.That(FileSignatureValidator.Matches(".jpeg", Jpeg), Is.True);
            Assert.That(FileSignatureValidator.Matches(".webp", Webp), Is.True);
            Assert.That(FileSignatureValidator.Matches(".xlsx", Zip), Is.True);
            Assert.That(FileSignatureValidator.Matches(".docx", Zip), Is.True);
        });
    }

    [Test]
    public void Spoofed_content_is_rejected()
    {
        // Deliberate hardening: a text file claiming to be a PDF fails.
        Assert.That(FileSignatureValidator.Matches(".pdf", Text), Is.False);
        Assert.That(FileSignatureValidator.Matches(".png", Text), Is.False);
        Assert.That(FileSignatureValidator.Matches(".xlsx", Pdf), Is.False);
    }

    [Test]
    public void Unknown_extensions_never_match()
    {
        Assert.That(FileSignatureValidator.Matches(".exe", Zip), Is.False);
        Assert.That(FileSignatureValidator.Matches(".sh", Text), Is.False);
    }

    [Test]
    public void Truncated_signatures_do_not_match()
    {
        Assert.That(FileSignatureValidator.Matches(".pdf", [0x25, 0x50]), Is.False);
        Assert.That(FileSignatureValidator.Matches(".png", [0x89, 0x50]), Is.False);
    }
}
