using System.Net;
using System.Net.Sockets;
using Backend.Database;
using Backend.Hosting;
using Microsoft.Extensions.Configuration;

namespace Tests.Unit;

/// <summary>
/// SMTP sender configuration and failure classification. The successful
/// STARTTLS delivery is covered by the browser suite against the .NET SMTP
/// fixture with a CI-trusted certificate; a local success test would need a
/// trusted test CA. Implicit TLS is retired by configuration validation.
/// </summary>
[Category("Unit")]
public sealed class SmtpEmailSenderTests
{
    [Test]
    public void Unpaired_credentials_are_rejected_as_unavailable()
    {
        var sender = Sender(new Dictionary<string, string?>
        {
            ["SMTP_HOST"] = "127.0.0.1",
            ["SMTP_FROM"] = "ghe@example.test",
            ["SMTP_USERNAME"] = "user-without-password",
        });
        var error = Assert.ThrowsAsync<DomainException>(() =>
            sender.SendAsync("to@example.test", "subject", "body", CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(503));
    }

    [Test]
    public async Task Unreachable_server_is_classified_as_a_send_failure()
    {
        var sender = Sender(new Dictionary<string, string?>
        {
            ["SMTP_HOST"] = "127.0.0.1",
            ["SMTP_PORT"] = FreePort().ToString(),
            ["SMTP_FROM"] = "ghe@example.test",
        });
        Assert.That(await sender.SendAsync("to@example.test", "subject", "body", CancellationToken.None),
            Is.EqualTo("smtp_send_failed"));
    }

    [Test]
    public async Task Server_without_starttls_is_classified_as_a_send_failure()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream);
            await using var writer = new StreamWriter(stream) { AutoFlush = true, NewLine = "\r\n" };
            await writer.WriteLineAsync("220 test ESMTP");
            while (await reader.ReadLineAsync() is { } line)
            {
                if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("250-test");
                    await writer.WriteLineAsync("250 SIZE 1000000");
                }
                else if (line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("221 bye");
                    break;
                }
                else
                {
                    await writer.WriteLineAsync("250 ok");
                }
            }
        });

        try
        {
            var sender = Sender(new Dictionary<string, string?>
            {
                ["SMTP_HOST"] = "127.0.0.1",
                ["SMTP_PORT"] = port.ToString(),
                ["SMTP_FROM"] = "ghe@example.test",
            });
            Assert.That(await sender.SendAsync("to@example.test", "subject", "body", CancellationToken.None),
                Is.EqualTo("smtp_send_failed"));
        }
        finally
        {
            listener.Stop();
            await server;
        }
    }

    private static SmtpEmailSender Sender(Dictionary<string, string?> values) =>
        new(new StaticConfiguration(values));

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed class StaticConfiguration(IReadOnlyDictionary<string, string?> values) : IConfiguration
    {
        public string? this[string key]
        {
            get => values.TryGetValue(key, out var value) ? value : null;
            set => throw new NotSupportedException();
        }

        public IConfigurationSection GetSection(string key) => throw new NotSupportedException();

        public IEnumerable<IConfigurationSection> GetChildren() => [];

        public Microsoft.Extensions.Primitives.IChangeToken GetReloadToken() =>
            new Microsoft.Extensions.Primitives.CancellationChangeToken(new CancellationToken(canceled: true));
    }
}
