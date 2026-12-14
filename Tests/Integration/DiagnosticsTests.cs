using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using GheDiagnostics;
using GheFixtures;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Tests.Integration;

/// <summary>
/// Operator preflight diagnostics: SMTP stages against the .NET SMTP fixture
/// (trusted test CA), HIS/OIDC stages against fake handlers, the read-only
/// email-database contract against a disposable PostgreSQL database, and the
/// Azurite preflight when an emulator endpoint is configured.
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed class DiagnosticsTests
{
    private const string DiagnosticsDb = "ghe_dotnet_diagnostics";
    private const string DriftDb = "ghe_dotnet_diagnostics_drift";

    private static NpgsqlDataSource? _dataSource;
    private static NpgsqlDataSource? _driftSource;
    private static bool _clusterIgnored;
    private static string _ignoreReason = "TEST_DATABASE_URL not configured; skipping the diagnostics fixtures.";
    private readonly List<(string CertPath, string KeyPath)> _temporaryCertificates = [];

    [OneTimeSetUp]
    public async Task DeploySchemaAsync()
    {
        var clusterUrl = Environment.GetEnvironmentVariable("TEST_DATABASE_URL");
        if (string.IsNullOrWhiteSpace(clusterUrl))
        {
            _clusterIgnored = true;
            return;
        }

        NpgsqlConnectionStringBuilder cluster;
        try
        {
            var parsed = new NpgsqlConnectionStringBuilder(clusterUrl);
            if (string.IsNullOrWhiteSpace(parsed.Host))
            {
                throw new InvalidOperationException("no host");
            }

            // Database integration fixtures create and drop fixed disposable
            // databases. Refuse application-shaped database URLs so an
            // accidental TEST_DATABASE_URL copy from DATABASE_URL cannot
            // drop a real application database with one of these names.
            if (parsed.Database is not ("postgres" or "template0" or "template1"))
            {
                _clusterIgnored = true;
                _ignoreReason = "TEST_DATABASE_URL must target a PostgreSQL maintenance database (postgres/template0/template1), not an application database.";
                return;
            }

            cluster = parsed;
        }
        catch (Exception exception)
        {
            _clusterIgnored = true;
            _ignoreReason = $"TEST_DATABASE_URL is not a usable PostgreSQL URL ({exception.GetType().Name}).";
            return;
        }

        try
        {
            await using var adminConnection = await NpgsqlDataSource
                .Create(WithDatabase(cluster, "postgres"))
                .OpenConnectionAsync();
            foreach (var database in new[] { DiagnosticsDb, DriftDb })
            {
                await using (var drop = new NpgsqlCommand(
                    $"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", adminConnection))
                {
                    await drop.ExecuteNonQueryAsync();
                }

                await using var create = new NpgsqlCommand(
                    $"CREATE DATABASE \"{database}\"", adminConnection);
                await create.ExecuteNonQueryAsync();
            }
        }
        catch (PostgresException exception) when (exception.SqlState == "42501")
        {
            _clusterIgnored = true;
            _ignoreReason = "TEST_DATABASE_URL credentials cannot create disposable databases (CREATEDB required).";
            return;
        }

        _dataSource = NpgsqlDataSource.Create(WithDatabase(cluster, DiagnosticsDb));
        await Backend.Database.PostgresMigrationRunner.RunAsync(
            _dataSource, NullLogger.Instance, CancellationToken.None);

        // A deliberately drifted schema: one EmailOutbox column, no procedure.
        _driftSource = NpgsqlDataSource.Create(WithDatabase(cluster, DriftDb));
        await using var driftConnection = await _driftSource.OpenConnectionAsync();
        await using var drift = new NpgsqlCommand(
            """CREATE TABLE "EmailOutbox" (id bigint PRIMARY KEY, status text)""", driftConnection);
        await drift.ExecuteNonQueryAsync();
    }

    [Test]
    public async Task Email_database_contract_passes_on_the_migrated_schema()
    {
        var report = await EmailDatabaseDiagnostic.RunAsync(Source(), CancellationToken.None);
        Assert.That(report.Passed, Is.True, string.Join(", ", report.Stages.Select(stage => $"{stage.Name}:{stage.Code}")));
    }

    [Test]
    public async Task Email_database_contract_detects_schema_drift()
    {
        if (_clusterIgnored)
        {
            Assert.Ignore(_ignoreReason);
        }

        var report = await EmailDatabaseDiagnostic.RunAsync(_driftSource!, CancellationToken.None);
        var codes = report.Stages.ToDictionary(stage => stage.Name, stage => stage.Code);
        Assert.Multiple(() =>
        {
            Assert.That(report.Passed, Is.False);
            Assert.That(codes["email_outbox_columns"], Is.EqualTo("missing=16"));
            Assert.That(codes["enqueue_procedure"], Is.EqualTo("procedure_missing"));
        });
    }

    [Test]
    public async Task Smtp_preflight_passes_against_the_fixture_with_a_trusted_ca()
    {
        var (certPath, keyPath, _) = CreateCertificate();
        var port = FreePort();
        await using var inbox = new SmtpInbox(port, LoadServerCertificate(certPath, keyPath));
        inbox.Start();

        var report = await SmtpDiagnostic.RunAsync(
            new SmtpProbeSettings("127.0.0.1", port, "ghe-diagnostics@example.test", null, null),
            sendTest: false, recipient: null, caFile: certPath, CancellationToken.None);
        Assert.That(report.Passed, Is.True, string.Join(", ", report.Stages.Select(stage => $"{stage.Name}:{stage.Code}")));
        Assert.That(report.Stages.Select(stage => stage.Name).ToList(),
            Is.EqualTo(new[] { "configuration", "dns", "tcp", "greeting", "starttls", "tls", "ehlo_tls" }));
    }

    [Test]
    public async Task Smtp_preflight_rejects_the_fixture_certificate_without_the_ca()
    {
        var (certPath, keyPath, _) = CreateCertificate();
        var port = FreePort();
        await using var inbox = new SmtpInbox(port, LoadServerCertificate(certPath, keyPath));
        inbox.Start();

        var report = await SmtpDiagnostic.RunAsync(
            new SmtpProbeSettings("127.0.0.1", port, "ghe-diagnostics@example.test", null, null),
            sendTest: false, recipient: null, caFile: null, CancellationToken.None);
        Assert.That(report.Passed, Is.False);
        Assert.That(report.Stages.Single(stage => stage.Name == "tls").Code, Is.EqualTo("tls_validation_failed"));
    }

    [Test]
    public async Task Smtp_preflight_reports_missing_starttls_and_closed_ports()
    {
        using var plain = new PlainSmtpServer();
        var plainReport = await SmtpDiagnostic.RunAsync(
            new SmtpProbeSettings("127.0.0.1", plain.Port, "ghe-diagnostics@example.test", null, null),
            sendTest: false, recipient: null, caFile: null, CancellationToken.None);
        Assert.That(plainReport.Stages.Single(stage => stage.Name == "starttls").Code, Is.EqualTo("not_offered"));

        var closedReport = await SmtpDiagnostic.RunAsync(
            new SmtpProbeSettings("127.0.0.1", FreePort(), "ghe-diagnostics@example.test", null, null),
            sendTest: false, recipient: null, caFile: null, CancellationToken.None);
        Assert.That(closedReport.Stages.Single(stage => stage.Name == "tcp").Code, Is.EqualTo("tcp_failed"));

        var invalidReport = await SmtpDiagnostic.RunAsync(
            new SmtpProbeSettings("127.0.0.1", 465, "ghe-diagnostics@example.test", null, null),
            sendTest: false, recipient: null, caFile: null, CancellationToken.None);
        Assert.That(invalidReport.Stages.Single(stage => stage.Name == "configuration").Code,
            Is.EqualTo("implicit_tls_unsupported"));
    }

    [TestCase("ok", "json_body")]
    [TestCase("unauthorized", "auth_rejected")]
    [TestCase("redirect", "redirect_rejected")]
    [TestCase("malformed", "non_json_body")]
    [TestCase("timeout", "timeout")]
    [TestCase("empty", "json_body")]
    public async Task His_preflight_classifies_outcomes(string scenario, string expectedCode)
    {
        using var client = new HttpClient(new ScenarioHandler(scenario));
        var report = await HisDiagnostic.RunAsync(
            client,
            new HisProbeSettings("https://his.test/staff", "test-token", ["his.test"]),
            "HB-204478",
            CancellationToken.None);
        var codes = report.Stages.Select(entry => entry.Code).ToList();
        Assert.That(codes, Has.Some.StartsWith(expectedCode),
            $"{scenario}: {string.Join(",", codes)}");
    }

    [Test]
    public async Task His_preflight_prints_response_shape_and_full_json_but_hides_token()
    {
        using var client = new HttpClient(new ScenarioHandler("ok"));
        var report = await HisDiagnostic.RunAsync(
            client,
            new HisProbeSettings("https://his.test/staff", "test-token", ["his.test"]),
            "HB-204478",
            CancellationToken.None);
        using var writer = new StringWriter();
        report.WriteTo(writer);
        var text = writer.ToString();
        Assert.Multiple(() =>
        {
            Assert.That(text, Does.Contain("$.data[].employeeCode: string"));
            Assert.That(text, Does.Contain("Response JSON:"));
            Assert.That(text, Does.Contain("Nomvula Dlamini"));
            Assert.That(text, Does.Contain("nomvula@hb.co.za"));
            Assert.That(text, Does.Contain("HB-204478"));
            Assert.That(text, Does.Not.Contain("test-token"));
        });
    }

    [Test]
    public async Task His_preflight_rejects_invalid_endpoints_and_missing_identifiers()
    {
        using var client = new HttpClient(new ScenarioHandler("ok"));
        var insecure = await HisDiagnostic.RunAsync(
            client, new HisProbeSettings("http://his.test/staff", null, ["his.test"]), "HB-1", CancellationToken.None);
        var notAllowed = await HisDiagnostic.RunAsync(
            client, new HisProbeSettings("https://his.test/staff", null, ["other.test"]), "HB-1", CancellationToken.None);
        var noEmployee = await HisDiagnostic.RunAsync(
            client, new HisProbeSettings("https://his.test/staff", null, ["his.test"]), null, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(insecure.Stages[0].Code, Is.EqualTo("invalid_endpoint"));
            Assert.That(notAllowed.Stages[0].Code, Is.EqualTo("host_not_allowed"));
            Assert.That(noEmployee.Stages[0].Code, Is.EqualTo("lookup_required"));
        });
    }

    [Test]
    public async Task Oidc_preflight_probes_discovery_jwks_and_authorize_without_tokens()
    {
        using var client = new HttpClient(new OidcHandler());
        var report = await OidcDiagnostic.RunAsync(
            client,
            new OidcProbeSettings(
                "https://login.test/ghe", "https://login.test/ghe", "api://ghe",
                "spa-client", "access_as_user", "spa-client", "https://login.test/ghe",
                "api://ghe/access_as_user", "http://localhost:5173", null),
            CancellationToken.None);
        var codes = report.Stages.ToDictionary(stage => stage.Name, stage => stage.Code);
        Assert.Multiple(() =>
        {
            Assert.That(codes["authority"], Is.EqualTo("valid_https_or_loopback_http"));
            Assert.That(codes["issuer_authority"], Is.EqualTo("matches"));
            Assert.That(codes["audience"], Is.EqualTo("configured"));
            Assert.That(codes["spa_client_allowlist"], Is.EqualTo("allowed"));
            Assert.That(codes["scope_alignment"], Is.EqualTo("matches"));
            Assert.That(codes["discovery"], Is.EqualTo("issuer_matches"));
            Assert.That(codes["jwks"], Is.EqualTo("keys=1"));
            Assert.That(codes["authorize"], Is.EqualTo("login_required_expected"));
        });
    }

    [Test]
    public async Task Oidc_preflight_reports_issuer_mismatch_and_malformed_metadata()
    {
        using var mismatchClient = new HttpClient(new OidcHandler());
        var mismatch = await OidcDiagnostic.RunAsync(
            mismatchClient,
            new OidcProbeSettings("https://login.test/ghe", "https://login.test/other", null, null, null, null, null, null, null, null),
            CancellationToken.None);
        Assert.That(mismatch.Stages.Single(stage => stage.Name == "issuer_authority").Code, Is.EqualTo("mismatch"));

        using var malformedClient = new HttpClient(new OidcHandler(malformedMetadata: true));
        var malformed = await OidcDiagnostic.RunAsync(
            malformedClient,
            new OidcProbeSettings("https://login.test/ghe", "https://login.test/ghe", null, null, null, null, null, null, null, null),
            CancellationToken.None);
        Assert.That(malformed.Stages.Single(stage => stage.Name == "discovery").Code, Is.EqualTo("malformed_metadata"));
    }

    [TestCase("api://12345678-1234-1234-1234-123456789abc/access_as_user", true)]
    [TestCase("https://api.example.test/access_as_user", true)]
    [TestCase("api://resource/path/access_as_user", false)]
    [TestCase("https://api.example.test/path?query/access_as_user", false)]
    [TestCase("api://resource/access_as_user/extra", false)]
    public void Oidc_scope_parser_matches_node_resource_and_scope_format(string scope, bool expectedValid)
    {
        var parsed = OidcDiagnostic.ParseScopeForTest(scope);
        Assert.That(parsed is not null, Is.EqualTo(expectedValid));
        if (parsed is not null)
        {
            Assert.That(parsed.Value.Name, Is.EqualTo("access_as_user"));
        }
    }

    [Test]
    public async Task Azurite_preflight_uses_authenticated_read_only_calls()
    {
        var connectionString = Environment.GetEnvironmentVariable("AZURITE_CONNECTION_STRING");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            Assert.Ignore("AZURITE_CONNECTION_STRING not configured; skipping the storage preflight.");
        }

        var report = await AzuriteDiagnostic.RunAsync(
            new Azure.Storage.Blobs.BlobServiceClient(connectionString),
            Environment.GetEnvironmentVariable("AZURITE_CONTAINER") ?? "ghe-attachments",
            CancellationToken.None);
        var service = report.Stages.Single(stage => stage.Name == "service");
        Assert.That(service.Passed, Is.True, service.Code);
    }

    private static NpgsqlDataSource Source()
    {
        if (_clusterIgnored)
        {
            Assert.Ignore(_ignoreReason);
        }

        return _dataSource!;
    }

    private static string WithDatabase(NpgsqlConnectionStringBuilder source, string database) =>
        new NpgsqlConnectionStringBuilder
        {
            Host = source.Host,
            Port = source.Port,
            Username = source.Username,
            Password = source.Password,
            SslMode = source.SslMode,
            Database = database,
        }.ConnectionString;

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private (string CertPath, string KeyPath, X509Certificate2 Certificate) CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyCertSign, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        request.CertificateExtensions.Add(san.Build());
        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        var certPath = Path.Combine(Path.GetTempPath(), $"ghe-diag-{Guid.NewGuid():N}.crt");
        var keyPath = Path.Combine(Path.GetTempPath(), $"ghe-diag-{Guid.NewGuid():N}.key");
        File.WriteAllText(certPath, certificate.ExportCertificatePem());
        File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());
        _temporaryCertificates.Add((certPath, keyPath));
        return (certPath, keyPath, certificate);
    }

    private static X509Certificate2 LoadServerCertificate(string certPath, string keyPath)
    {
        var pem = X509Certificate2.CreateFromPemFile(certPath, keyPath);
        return X509CertificateLoader.LoadPkcs12(
            pem.Export(X509ContentType.Pkcs12), password: null,
            keyStorageFlags: OperatingSystem.IsWindows()
                ? X509KeyStorageFlags.UserKeySet
                : X509KeyStorageFlags.EphemeralKeySet);
    }

    [OneTimeTearDown]
    public async Task DisposeAsync()
    {
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
            _dataSource = null;
        }

        if (_driftSource is not null)
        {
            await _driftSource.DisposeAsync();
            _driftSource = null;
        }

        foreach (var (certPath, keyPath) in _temporaryCertificates)
        {
            File.Delete(certPath);
            File.Delete(keyPath);
        }
    }

    /// <summary>Plain SMTP server without STARTTLS.</summary>
    private sealed class PlainSmtpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();

        public PlainSmtpServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptAsync);
        }

        public int Port { get; }

        private async Task AcceptAsync()
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream);
                await using var writer = new StreamWriter(stream) { AutoFlush = true, NewLine = "\r\n" };
                await writer.WriteLineAsync("220 plain ESMTP");
                while (await reader.ReadLineAsync() is { } line)
                {
                    if (line.StartsWith("EHLO", StringComparison.OrdinalIgnoreCase))
                    {
                        await writer.WriteLineAsync("250 plain");
                    }
                    else if (line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                    else
                    {
                        await writer.WriteLineAsync("250 ok");
                    }
                }
            }
            catch (Exception)
            {
                // The diagnostic closes the session; nothing to report.
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
        }
    }

    private sealed class ScenarioHandler(string scenario) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (scenario == "timeout")
            {
                throw new TaskCanceledException();
            }

            if (scenario == "unauthorized")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            if (scenario == "redirect")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect));
            }

            if (scenario == "malformed")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("not json", Encoding.UTF8, "application/json"),
                });
            }

            object body = scenario == "empty"
                ? new { success = true, data = Array.Empty<object>() }
                : new
                {
                    success = true,
                    data = new[]
                    {
                        new
                        {
                            employeeCode = "HB-204478",
                            fullName = "Nomvula Dlamini",
                            email = "nomvula@hb.co.za",
                            departmentName = "Marketing",
                            jobTitle = "Senior Brand Manager",
                            branchName = "HOLLYWOODBETS",
                            managerEmployeeCode = "HB-10001",
                            employmentStatus = "Active",
                            employmentType = "Permanent",
                        },
                    },
                };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class OidcHandler(bool malformedMetadata = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("/.well-known/openid-configuration", StringComparison.Ordinal))
            {
                return Task.FromResult(malformedMetadata
                    ? new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("not json", Encoding.UTF8, "application/json"),
                    }
                    : Json(new
                    {
                        issuer = "https://login.test/ghe",
                        jwks_uri = "https://login.test/ghe/jwks",
                        authorization_endpoint = "https://login.test/ghe/authorize",
                    }));
            }

            if (url.Contains("/jwks", StringComparison.Ordinal))
            {
                return Task.FromResult(Json(new { keys = new[] { new { kid = "k1", kty = "RSA", n = "abc", e = "AQAB" } } }));
            }

            if (url.Contains("/authorize", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                redirect.Headers.Location = new Uri(
                    "http://localhost:5173?error=login_required&error_description=no+session");
                return Task.FromResult(redirect);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
    }
}
