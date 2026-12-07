using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace GheFixtures;

public sealed record CapturedEmail(string ReceivedAt, string Raw);

/// <summary>
/// Minimal SMTP capture server with STARTTLS plus an HTTP inbox view (port of
/// <c>NodejsBackend/src/scripts/local-email-emulator.ts</c>). Test-only: it
/// accepts any sender/recipient, stores the last 50 raw messages, and never
/// forwards mail.
/// </summary>
public sealed class SmtpInbox : IAsyncDisposable
{
    private const int MaxMessages = 50;

    private readonly int _port;
    private readonly X509Certificate2 _certificate;
    private readonly ConcurrentQueue<CapturedEmail> _messages = new();
    private readonly CancellationTokenSource _stop = new();
    private TcpListener? _listener;
    private Task? _acceptLoop;

    public SmtpInbox(int port, X509Certificate2 certificate)
    {
        _port = port;
        _certificate = certificate;
    }

    public IReadOnlyList<CapturedEmail> Messages => _messages.ToArray();

    public void Clear()
    {
        while (_messages.TryDequeue(out _))
        {
        }
    }

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Loopback, _port);
        _listener.Start();
        _acceptLoop = AcceptLoopAsync(_stop.Token);
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = HandleClientAsync(client, cancellationToken);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                var session = new SmtpSession(stream, _certificate, _messages, cancellationToken);
                await session.RunAsync();
            }
            catch (IOException)
            {
                // Client disconnects are normal in the emulator.
            }
            catch (SocketException)
            {
            }
            catch (AuthenticationException)
            {
                // A failed STARTTLS handshake only drops that session.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener?.Stop();
        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop;
            }
            catch (OperationCanceledException)
            {
            }
        }

        _stop.Dispose();
    }

    private sealed class SmtpSession(
        NetworkStream transport,
        X509Certificate2 certificate,
        ConcurrentQueue<CapturedEmail> messages,
        CancellationToken cancellationToken)
    {
        private Stream _stream = transport;
        private StreamReader _reader = new(transport, new UTF8Encoding(false), false, leaveOpen: true);
        private StreamWriter _writer = new(transport, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
        private bool _secure;

        public async Task RunAsync()
        {
            if (!_secure)
            {
                await WriteLineAsync("220 ghe-local-email ESMTP");
            }

            var data = new StringBuilder();
            var inData = false;
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await _reader.ReadLineAsync(cancellationToken);
                if (line is null)
                {
                    return;
                }

                if (inData)
                {
                    if (line == ".")
                    {
                        messages.Enqueue(new CapturedEmail(DateTime.UtcNow.ToString("o"), data.ToString()));
                        while (messages.Count > MaxMessages)
                        {
                            messages.TryDequeue(out _);
                        }

                        data.Clear();
                        inData = false;
                        await WriteLineAsync("250 queued");
                    }
                    else
                    {
                        data.Append(line).Append('\n');
                    }
                }
                else if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase) ||
                         line.StartsWith("HELO", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteLineAsync(_secure
                        ? "250-ghe-local-email\r\n250 SIZE 1000000"
                        : "250-ghe-local-email\r\n250-STARTTLS\r\n250 SIZE 1000000");
                }
                else if (string.Equals(line, "STARTTLS", StringComparison.OrdinalIgnoreCase) && !_secure)
                {
                    await WriteLineAsync("220 Ready to start TLS");
                    await UpgradeToTlsAsync();
                }
                else if (string.Equals(line, "DATA", StringComparison.OrdinalIgnoreCase))
                {
                    inData = true;
                    await WriteLineAsync("354 end with <CRLF>.<CRLF>");
                }
                else if (string.Equals(line, "QUIT", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteLineAsync("221 bye");
                    return;
                }
                else
                {
                    await WriteLineAsync("250 ok");
                }
            }
        }

        private async Task WriteLineAsync(string line)
        {
            await _writer.WriteLineAsync(line);
            await _writer.FlushAsync();
        }

        private async Task UpgradeToTlsAsync()
        {
            var ssl = new SslStream(transport, leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            }, cancellationToken);
            _stream = ssl;
            _reader = new StreamReader(ssl, new UTF8Encoding(false), false, leaveOpen: true);
            _writer = new StreamWriter(ssl, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
            _secure = true;
        }
    }
}
