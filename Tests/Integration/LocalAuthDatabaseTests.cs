using System.Security.Cryptography;
using System.Text;
using Backend.Authentication;
using Backend.Database;
using Backend.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Tests.Integration;

[Category("Integration")]
[Category("Database")]
public sealed class LocalAuthDatabaseTests
{
    private const string DatabaseName = "ghe_dotnet_local_auth";
    private const long UserId = 9801;
    private const string ValidCode = "417263";
    private static NpgsqlDataSource? _dataSource;
    private static bool _clusterIgnored;
    private static string _ignoreReason = "TEST_DATABASE_URL not configured; skipping local-auth database tests.";

    [OneTimeSetUp]
    public async Task DeploySchemaAndSeedAsync()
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

            cluster = WithDatabase(parsed, "postgres");
        }
        catch (Exception exception)
        {
            _clusterIgnored = true;
            _ignoreReason = $"TEST_DATABASE_URL is not a usable PostgreSQL URL ({exception.GetType().Name}).";
            return;
        }

        try
        {
            await using var admin = await NpgsqlDataSource.Create(cluster.ConnectionString).OpenConnectionAsync();
            await using (var drop = new NpgsqlCommand(
                $"DROP DATABASE IF EXISTS \"{DatabaseName}\" WITH (FORCE)", admin))
            {
                await drop.ExecuteNonQueryAsync();
            }

            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{DatabaseName}\"", admin);
            await create.ExecuteNonQueryAsync();
        }
        catch (PostgresException exception) when (exception.SqlState == "42501")
        {
            _clusterIgnored = true;
            _ignoreReason = "TEST_DATABASE_URL credentials cannot create disposable databases (CREATEDB required).";
            return;
        }

        _dataSource = NpgsqlDataSource.Create(WithDatabase(cluster, DatabaseName).ConnectionString);
        await PostgresMigrationRunner.RunAsync(_dataSource, NullLogger.Instance, CancellationToken.None);
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var seed = new NpgsqlCommand(
            """
            INSERT INTO "User"
                (id, name, email, role, "teamMemberNumber", position, "localAuthEnabled",
                 "passwordHash", "passwordEnrollmentRequired", "isActive", "updatedAt")
            VALUES ($1, 'Local Auth Test', 'local-auth-test@verify.test', 'teamMember',
                    'LOCAL-9801', 'Analyst', true, 'unused', false, true, now())
            """, connection);
        seed.Parameters.AddWithValue(UserId);
        await seed.ExecuteNonQueryAsync();
    }

    [OneTimeTearDown]
    public async Task DisposeAsync()
    {
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
        }
    }

    [Test]
    public async Task Login_wrong_codes_persist_attempts_and_audit_events()
    {
        SkipIfUnavailable();
        var challengeId = await InsertChallengeAsync("login");
        var service = NewService();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            AssertUnauthorized(() => service.VerifyAsync(challengeId, "000000", CancellationToken.None));
        }

        AssertUnauthorized(() => service.VerifyAsync(challengeId, ValidCode, CancellationToken.None));
        Assert.That(await ReadAttemptsAsync(challengeId), Is.EqualTo(5));
        Assert.That(await ReadFailedAuditCountAsync(), Is.EqualTo(5));
    }

    [Test]
    public async Task Password_reset_rejects_login_challenge_without_consuming_it()
    {
        SkipIfUnavailable();
        var challengeId = await InsertChallengeAsync("login", ValidCode);
        var service = NewService();

        AssertUnauthorized(() => service.CompletePasswordResetAsync(
            challengeId, ValidCode, "NewSafePassword!2026", CancellationToken.None));

        Assert.That(await ReadAttemptsAsync(challengeId), Is.Zero);
        Assert.That(await ReadConsumedAsync(challengeId), Is.False);
    }

    [Test]
    public async Task Password_reset_wrong_codes_persist_attempts_and_enforce_cap()
    {
        SkipIfUnavailable();
        var challengeId = await InsertChallengeAsync("password_reset");
        var service = NewService();

        for (var attempt = 0; attempt < 10; attempt++)
        {
            AssertUnauthorized(() => service.CompletePasswordResetAsync(
                challengeId, "000000", "NewSafePassword!2026", CancellationToken.None));
        }

        AssertUnauthorized(() => service.CompletePasswordResetAsync(
            challengeId, ValidCode, "NewSafePassword!2026", CancellationToken.None));
        Assert.That(await ReadAttemptsAsync(challengeId), Is.EqualTo(10));
        Assert.That(await ReadConsumedAsync(challengeId), Is.False);
    }

    [TearDown]
    public async Task ResetUserCredentialsAsync()
    {
        if (_clusterIgnored)
        {
            return;
        }

        await using var connection = await _dataSource!.OpenConnectionAsync();
        // One statement per command: Npgsql's extended protocol rejects
        // multiple commands in a parameterized command text.
        await using (var reset = new NpgsqlCommand("""
            UPDATE "User" SET "passwordHash" = 'unused', "passwordEnrollmentRequired" = false
            WHERE id = $1
            """, connection))
        {
            reset.Parameters.AddWithValue(UserId);
            await reset.ExecuteNonQueryAsync();
        }

        await using (var challenges = new NpgsqlCommand(
            """DELETE FROM "LocalAuthChallenge" WHERE "userId" = $1""", connection))
        {
            challenges.Parameters.AddWithValue(UserId);
            await challenges.ExecuteNonQueryAsync();
        }
    }

    [Test]
    public async Task Expired_challenge_is_rejected()
    {
        SkipIfUnavailable();
        var challengeId = await InsertChallengeAsync("login");
        var expiredAt = DateTime.SpecifyKind(DateTime.UtcNow.AddMinutes(-1), DateTimeKind.Unspecified);
        await using (var connection = await _dataSource!.OpenConnectionAsync())
        await using (var expire = new NpgsqlCommand(
            """UPDATE "LocalAuthChallenge" SET "expiresAt" = $1 WHERE id = $2""",
            connection))
        {
            expire.Parameters.AddWithValue(expiredAt);
            expire.Parameters.AddWithValue(challengeId);
            await expire.ExecuteNonQueryAsync();
        }

        AssertUnauthorized(() => NewService().VerifyAsync(challengeId, ValidCode, CancellationToken.None));
    }

    [Test]
    public async Task Password_reset_with_valid_code_updates_the_hash_and_consumes_the_challenge()
    {
        SkipIfUnavailable();
        var challengeId = await InsertChallengeAsync("password_reset");

        await NewService().CompletePasswordResetAsync(
            challengeId, ValidCode, "NewSafePassword!2026", CancellationToken.None);

        var hash = await ReadPasswordHashAsync();
        var consumed = await ReadConsumedAsync(challengeId);
        Assert.Multiple(() =>
        {
            Assert.That(consumed, Is.True);
            Assert.That(hash, Does.StartWith("scrypt$"));
            Assert.That(hash, Is.Not.EqualTo("unused"));
        });
    }

    [Test]
    public async Task Enroll_with_valid_enrollment_token_sets_the_password()
    {
        SkipIfUnavailable();
        var challengeId = await InsertChallengeAsync("login");
        await using (var connection = await _dataSource!.OpenConnectionAsync())
        {
            await using (var user = new NpgsqlCommand("""
                UPDATE "User" SET "passwordHash" = NULL, "passwordEnrollmentRequired" = true
                WHERE id = $1
                """, connection))
            {
                user.Parameters.AddWithValue(UserId);
                await user.ExecuteNonQueryAsync();
            }

            await using var challenge = new NpgsqlCommand(
                """UPDATE "LocalAuthChallenge" SET "consumedAt" = now() WHERE id = $1""", connection);
            challenge.Parameters.AddWithValue(challengeId);
            await challenge.ExecuteNonQueryAsync();
        }

        var token = await NewService().EnrollAsync(
            challengeId, "EnrolledPassword!2026", CancellationToken.None);

        var hash = await ReadPasswordHashAsync();
        var enrollmentRequired = await ReadEnrollmentRequiredAsync();
        Assert.Multiple(() =>
        {
            Assert.That(token, Is.Not.Empty);
            Assert.That(hash, Does.StartWith("scrypt$"));
            Assert.That(enrollmentRequired, Is.False);
        });
    }

    [Test]
    public async Task Enroll_rejects_a_password_outside_the_policy()
    {
        SkipIfUnavailable();
        var error = Assert.ThrowsAsync<DomainException>(() =>
            NewService().EnrollAsync("any-token", "short", CancellationToken.None));
        Assert.That(error!.StatusCode, Is.EqualTo(400));
    }

    private static async Task<string> ReadPasswordHashAsync()
    {
        await using var connection = await _dataSource!.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """SELECT "passwordHash" FROM "User" WHERE id = $1""", connection);
        command.Parameters.AddWithValue(UserId);
        return (await command.ExecuteScalarAsync() as string) ?? "";
    }

    private static async Task<bool> ReadEnrollmentRequiredAsync()
    {
        await using var connection = await _dataSource!.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            """SELECT "passwordEnrollmentRequired" FROM "User" WHERE id = $1""", connection);
        command.Parameters.AddWithValue(UserId);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private static LocalAuthService NewService() =>
        new(_dataSource!, new LocalTokenIssuer(), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

    private static void SkipIfUnavailable()
    {
        if (_clusterIgnored)
        {
            Assert.Ignore(_ignoreReason);
        }
    }

    private static void AssertUnauthorized(Func<Task> action)
    {
        var exception = Assert.ThrowsAsync<DomainException>(async () => await action());
        Assert.That(exception!.StatusCode, Is.EqualTo(401));
    }

    private static async Task<string> InsertChallengeAsync(string purpose, string code = ValidCode)
    {
        var id = Guid.NewGuid().ToString("N");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))).ToLowerInvariant();
        var expiresAt = DateTime.SpecifyKind(DateTime.UtcNow.AddMinutes(5), DateTimeKind.Unspecified);
        await using var connection = await _dataSource!.OpenConnectionAsync();
        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO "LocalAuthChallenge" (id, "userId", "otpHash", purpose, "expiresAt")
            VALUES ($1, $2, $3, $4, $5)
            """, connection);
        insert.Parameters.AddWithValue(id);
        insert.Parameters.AddWithValue(UserId);
        insert.Parameters.AddWithValue(hash);
        insert.Parameters.AddWithValue(purpose);
        insert.Parameters.AddWithValue(expiresAt);
        await insert.ExecuteNonQueryAsync();
        return id;
    }

    private static async Task<int> ReadAttemptsAsync(string challengeId)
    {
        await using var connection = await _dataSource!.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT attempts FROM \"LocalAuthChallenge\" WHERE id = $1", connection);
        command.Parameters.AddWithValue(challengeId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<bool> ReadConsumedAsync(string challengeId)
    {
        await using var connection = await _dataSource!.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT \"consumedAt\" IS NOT NULL FROM \"LocalAuthChallenge\" WHERE id = $1", connection);
        command.Parameters.AddWithValue(challengeId);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<int> ReadFailedAuditCountAsync()
    {
        await using var connection = await _dataSource!.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM \"LocalAuthEvent\" WHERE \"userId\" = $1 AND action = 'otp_failed'",
            connection);
        command.Parameters.AddWithValue(UserId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static NpgsqlConnectionStringBuilder WithDatabase(
        NpgsqlConnectionStringBuilder source, string database) => new()
    {
        Host = source.Host,
        Port = source.Port,
        Username = source.Username,
        Password = source.Password,
        SslMode = source.SslMode,
        Database = database,
    };
}
