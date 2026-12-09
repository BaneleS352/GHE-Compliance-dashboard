using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace GheDiagnostics;

public sealed record SmtpProbeSettings(
    string Host, int Port, string From, string? Username, string? Password);

/// <summary>
/// Read-only SMTP preflight: configuration, DNS, TCP, greeting, EHLO/STARTTLS,
/// certificate-validated TLS, optional AUTH, and an explicitly requested test
/// message. Credentials, server replies, and message content are never
/// printed; only fixed stage codes.
/// </summary>
public static class SmtpDiagnostic
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static async Task<DiagnosticReport> RunAsync(
        SmtpProbeSettings settings,
        bool sendTest,
        string? recipient,
        string? caFile,
        CancellationToken cancellationToken)
    {
        var stages = new List<DiagnosticStage>();
        void Stage(string name, bool passed, string code, string? hint = null) =>
            stages.Add(new DiagnosticStage(name, passed, code, hint));

        var implicitTls = settings.Port == 465;
        var pairedCredentials =
            string.IsNullOrEmpty(settings.Username) == string.IsNullOrEmpty(settings.Password);
        var configured = !string.IsNullOrWhiteSpace(settings.Host) &&
                         settings.Port is > 0 and <= 65535 &&
                         !string.IsNullOrWhiteSpace(settings.From) &&
                         pairedCredentials && !implicitTls;
        Stage("configuration", configured,
            configured ? "valid"
                : implicitTls ? "implicit_tls_unsupported"
                : !pairedCredentials ? "unpaired_credentials"
                : "required_values_missing",
            implicitTls
                ? "Implicit TLS (port 465) is not supported; use STARTTLS on port 587/25."
                : "Set SMTP_HOST, SMTP_PORT, SMTP_FROM, and pair SMTP_USERNAME with SMTP_PASSWORD.");
        if (!configured)
        {
            return new DiagnosticReport("smtp", stages);
        }

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(settings.Host, cancellationToken);
        }
        catch (SocketException)
        {
            addresses = [];
        }

        Stage("dns", addresses.Length > 0, addresses.Length > 0 ? $"resolved={addresses.Length}" : "dns_failed",
            "Check the SMTP host name or DNS access.");
        if (addresses.Length == 0)
        {
            return new DiagnosticReport("smtp", stages);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(settings.Host, settings.Port, timeout.Token);
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException)
        {
            Stage("tcp", false, exception is OperationCanceledException ? "tcp_timeout" : "tcp_failed",
                "Check the host/port, firewall, and that the SMTP relay is running.");
            return new DiagnosticReport("smtp", stages);
        }

        Stage("tcp", true, "connected");
        var stream = client.GetStream();
        var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };

        var greeting = await ReadResponseAsync(reader, timeout.Token);
        Stage("greeting", greeting.Code == 220, greeting.Code == 220 ? "greeting_received" : $"unexpected_{greeting.Code}",
            "The server did not send a 220 greeting.");
        if (greeting.Code != 220)
        {
            return new DiagnosticReport("smtp", stages);
        }

        await writer.WriteLineAsync("EHLO ghe-diagnostics");
        var ehlo = await ReadResponseAsync(reader, timeout.Token);
        var startTlsOffered = ehlo.Lines.Any(line =>
            line.Contains("STARTTLS", StringComparison.OrdinalIgnoreCase));
        Stage("starttls", ehlo.Code == 250 && startTlsOffered,
            ehlo.Code != 250 ? $"unexpected_{ehlo.Code}" : startTlsOffered ? "offered" : "not_offered",
            "The relay does not advertise STARTTLS; the API requires TLS.");
        if (ehlo.Code != 250 || !startTlsOffered)
        {
            return new DiagnosticReport("smtp", stages);
        }

        await writer.WriteLineAsync("STARTTLS");
        var ready = await ReadResponseAsync(reader, timeout.Token);
        if (ready.Code != 220)
        {
            Stage("tls", false, $"unexpected_{ready.Code}", "The relay refused STARTTLS.");
            return new DiagnosticReport("smtp", stages);
        }

        using var ca = CertificateTrust.LoadCa(caFile);
        var ssl = new SslStream(stream, leaveInnerStreamOpen: false, (_, certificate, _, errors) =>
            Validate(certificate, errors, ca));
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = settings.Host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            }, timeout.Token);
        }
        catch (Exception exception) when (exception is AuthenticationException or IOException or OperationCanceledException)
        {
            Stage("tls", false, exception is OperationCanceledException ? "tls_timeout" : "tls_validation_failed",
                "The TLS handshake failed or the certificate was not trusted (use --ca for a private CA).");
            return new DiagnosticReport("smtp", stages);
        }

        Stage("tls", true, "established");
        reader = new StreamReader(ssl, Encoding.ASCII, leaveOpen: true);
        writer = new StreamWriter(ssl, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };

        // SMTP extensions are reset when TLS starts. Negotiate them again
        // before AUTH or MAIL FROM, as standard SMTP clients do.
        await writer.WriteLineAsync("EHLO ghe-diagnostics");
        var secureEhlo = await ReadResponseAsync(reader, timeout.Token);
        Stage("ehlo_tls", secureEhlo.Code == 250,
            secureEhlo.Code == 250 ? "accepted" : SmtpFailureCode("ehlo_tls", secureEhlo.Code),
            "The relay did not accept EHLO after STARTTLS.");
        if (secureEhlo.Code != 250)
        {
            return new DiagnosticReport("smtp", stages);
        }

        if (!string.IsNullOrEmpty(settings.Username))
        {
            await writer.WriteLineAsync("AUTH LOGIN");
            var userPrompt = await ReadResponseAsync(reader, timeout.Token);
            if (userPrompt.Code != 334)
            {
                Stage("auth", false, $"unexpected_{userPrompt.Code}", "The relay does not offer AUTH LOGIN.");
                return new DiagnosticReport("smtp", stages);
            }

            await writer.WriteLineAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.Username!)));
            var passwordPrompt = await ReadResponseAsync(reader, timeout.Token);
            await writer.WriteLineAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.Password!)));
            var authenticated = await ReadResponseAsync(reader, timeout.Token);
            Stage("auth", authenticated.Code == 235,
                passwordPrompt.Code == 334
                    ? authenticated.Code == 235 ? "authenticated" : $"rejected_{authenticated.Code}"
                    : $"unexpected_{passwordPrompt.Code}",
                "The relay rejected the credentials.");
            if (authenticated.Code != 235)
            {
                return new DiagnosticReport("smtp", stages);
            }
        }

        if (sendTest)
        {
            if (string.IsNullOrWhiteSpace(recipient))
            {
                Stage("send", false, "recipient_required", "--send-test requires --to <address>.");
            }
            else
            {
                await writer.WriteLineAsync($"MAIL FROM:<{settings.From}>");
                var mailFrom = await ReadResponseAsync(reader, timeout.Token);
                if (mailFrom.Code != 250)
                {
                    Stage("send", false, SmtpFailureCode("sender", mailFrom.Code),
                        mailFrom.Code == 0
                            ? "The relay closed the connection without replying to the sender command; check relay policy and server logs."
                            : "The relay rejected the configured sender address.");
                    return new DiagnosticReport("smtp", stages);
                }

                await writer.WriteLineAsync($"RCPT TO:<{recipient.Trim()}>");
                var rcpt = await ReadResponseAsync(reader, timeout.Token);
                if (rcpt.Code is not (250 or 251))
                {
                    Stage("send", false, SmtpFailureCode("recipient", rcpt.Code),
                        rcpt.Code == 0
                            ? "The relay closed the connection without replying to the recipient command; check relay policy and server logs."
                            : "The relay rejected this recipient; check relay authorization and recipient policy.");
                    return new DiagnosticReport("smtp", stages);
                }

                await writer.WriteLineAsync("DATA");
                var data = await ReadResponseAsync(reader, timeout.Token);
                if (data.Code != 354)
                {
                    Stage("send", false, SmtpFailureCode("data_command", data.Code),
                        data.Code == 0
                            ? "The relay closed the connection without replying to the DATA command; check relay policy and server logs."
                            : "The relay did not accept the message data command.");
                    return new DiagnosticReport("smtp", stages);
                }

                await writer.WriteLineAsync($"From: {settings.From}");
                await writer.WriteLineAsync($"To: {recipient.Trim()}");
                await writer.WriteLineAsync("Subject: GHE diagnostics test message");
                await writer.WriteLineAsync("");
                await writer.WriteLineAsync("This is a GHE diagnostics test message.");
                await writer.WriteLineAsync(".");
                var delivery = await ReadResponseAsync(reader, timeout.Token);
                Stage("send", delivery.Code == 250,
                    delivery.Code == 250 ? "accepted" : SmtpFailureCode("delivery", delivery.Code),
                    "The relay did not confirm acceptance of the test message; check sender/recipient authorization and relay policy.");
            }
        }

        await writer.WriteLineAsync("QUIT");
        return new DiagnosticReport("smtp", stages);
    }

    private static bool Validate(
        X509Certificate? certificate, SslPolicyErrors errors, X509Certificate2? customCa) =>
        CertificateTrust.Validate(certificate, errors, customCa);

    private static string SmtpFailureCode(string stage, int code) =>
        code == 0 ? $"{stage}_no_response" : $"{stage}_rejected_{code}";

    private sealed record SmtpResponse(int Code, IReadOnlyList<string> Lines);

    private static async Task<SmtpResponse> ReadResponseAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        var code = 0;
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                return new SmtpResponse(code == 0 ? 0 : code, lines);
            }

            if (line.Length >= 3 && int.TryParse(line[..3], out var parsed))
            {
                code = parsed;
            }

            lines.Add(line);
            if (line.Length < 4 || line[3] != '-')
            {
                return new SmtpResponse(code, lines);
            }
        }
    }
}
