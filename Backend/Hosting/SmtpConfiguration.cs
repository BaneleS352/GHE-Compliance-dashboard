using Backend.Configuration;
namespace Backend.Hosting;

/// <summary>
/// SMTP configuration standard shared with the operator preflight
/// (Tools/GheDiagnostics): STARTTLS only (implicit TLS retired), and
/// credentials must be paired before the sender is used.
/// </summary>
public static class SmtpConfiguration
{
    public static void Validate(IConfiguration configuration)
    {
        if (string.Equals(configuration[AppSettings.SmtpSecure], "true", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "SMTP_SECURE=true (implicit TLS) is not supported; use STARTTLS on port 587/25.");
        }

        if (string.Equals(configuration[AppSettings.SmtpPort], "465", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "SMTP_PORT=465 requires implicit TLS, which is not supported; use STARTTLS on port 587/25.");
        }

        if (string.IsNullOrWhiteSpace(configuration[AppSettings.SmtpHost]))
        {
            // No relay configured: email delivery stays disabled.
            return;
        }

        var username = configuration[AppSettings.SmtpUsername];
        var password = configuration[AppSettings.SmtpPassword];
        if (!string.IsNullOrEmpty(username) != !string.IsNullOrEmpty(password))
        {
            throw new InvalidOperationException(
                "SMTP_USERNAME and SMTP_PASSWORD must be configured together.");
        }
    }
}
