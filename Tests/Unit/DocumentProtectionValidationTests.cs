using Backend.Database;
using Backend.Services;

namespace Tests.Unit;

/// <summary>
/// Validation-order and safe-failure contract for the password-protection
/// route: size/password/magic-byte checks happen before any subprocess work,
/// unsupported content is 415, missing tooling is 503, and no path returns
/// the unprotected input (plan §Phase 7).
/// </summary>
[Category("Unit")]
public sealed class DocumentProtectionValidationTests
{
    private static readonly DocumentProtectionService Service = new();

    private static readonly byte[] Pdf =
    [
        0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E, 0x37,
        0x0A, 0x25, 0x25, 0x45, 0x4F, 0x46,
    ];

    private static readonly byte[] Xlsx =
    [
        0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x06, 0x00,
    ];

    private static DomainException Capture(Func<Task> action)
    {
        try
        {
            action().GetAwaiter().GetResult();
        }
        catch (DomainException captured)
        {
            return captured;
        }

        throw new InvalidOperationException("Expected a DomainException.");
    }

    [Test]
    public void Empty_content_is_rejected()
    {
        var failure = Capture(() => Service.ProtectAsync([], "long-enough-password", CancellationToken.None));
        Assert.That(failure.StatusCode, Is.EqualTo(400));
    }

    [Test]
    public void Oversize_content_is_rejected_before_tooling()
    {
        var oversized = new byte[10 * 1024 * 1024 + 1];
        oversized[0] = 0x25;
        oversized[1] = 0x50;
        var failure = Capture(() => Service.ProtectAsync(oversized, "long-enough-password", CancellationToken.None));
        Assert.That(failure.StatusCode, Is.EqualTo(413));
    }

    [TestCase("")]
    [TestCase("short")]
    [TestCase("1234567")]
    [TestCase("this-password-is-way-too-long-for-the-128-character-boundary-xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx")]
    public void Invalid_password_is_rejected(string password)
    {
        var failure = Capture(() => Service.ProtectAsync(Pdf, password, CancellationToken.None));
        Assert.That(failure.StatusCode, Is.EqualTo(400));
        Assert.That(failure.Message, Does.Contain("8-128"));
    }

    [Test]
    public void Non_pdf_or_xlsx_content_is_rejected_as_unsupported_media()
    {
        var text = "plain text not a document"u8.ToArray();
        var failure = Capture(() => Service.ProtectAsync(text, "long-enough-password", CancellationToken.None));
        Assert.That(failure.StatusCode, Is.EqualTo(415));
    }

    [Test]
    public void Missing_tooling_is_reported_as_unavailable_not_500()
    {
        // GHE_PROTECT_PYTHON / GHE_PROTECT_SCRIPT are intentionally unset in
        // the test environment: a valid document with a valid password must
        // produce 503 (never 500, never the unprotected input).
        Environment.SetEnvironmentVariable("GHE_PROTECT_PYTHON", null);
        Environment.SetEnvironmentVariable("GHE_PROTECT_SCRIPT", null);

        var failure = Capture(() => Service.ProtectAsync(Pdf, "long-enough-password", CancellationToken.None));
        Assert.That(failure.StatusCode, Is.EqualTo(503));

        var workbookFailure = Capture(() => Service.ProtectAsync(Xlsx, "long-enough-password", CancellationToken.None));
        Assert.That(workbookFailure.StatusCode, Is.EqualTo(503));
    }
}
