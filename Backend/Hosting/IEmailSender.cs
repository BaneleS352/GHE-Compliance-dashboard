namespace Backend.Hosting;

/// <summary>Outbound email port so workers can be tested with a fake
/// transport. Implementations report a sanitized error code, never a
/// provider message.</summary>
public interface IEmailSender
{
    bool Enabled { get; }

    Task<string?> SendAsync(
        string recipientEmail, string subject, string body, CancellationToken cancellationToken);
}
