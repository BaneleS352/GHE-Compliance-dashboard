using System.Security.Cryptography;
using Backend.Configuration;
using System.Text;
using Backend.Authentication;
using Backend.Crypto;
using Backend.Database;
using Backend.Hosting;
using Npgsql;

namespace Backend.Services;

/// <summary>
/// Local employee authentication flows (nonproduction only; gated by
/// LOCAL_AUTH_ENABLED with a Production startup guard, plan §Stage 1).
/// Port of Node `routes/auth.ts` + `services/localAuth.ts`: 5-minute
/// single-purpose OTP challenges with attempt caps, SHA-256-hashed codes,
/// scrypt password hashes byte-compatible with Node, audit events, and
/// anti-enumeration responses. One deliberate hardening: the login verify
/// step now rejects challenges created for password reset (cross-purpose
/// challenge consumption) — recorded as a contract change in the plan log.
/// </summary>
public sealed class LocalAuthService(NpgsqlDataSource dataSource, LocalTokenIssuer tokenIssuer, IConfiguration configuration)
{
    private const int OtpTtlMinutes = 5;
    private const int LoginMaxAttempts = 5;
    private const int ResetMaxAttempts = 10;
    private const string PurposeLogin = "login";
    private const string PurposePasswordReset = "password_reset";

    public bool Enabled =>
        string.Equals(configuration[AppSettings.LocalAuthEnabled], "true", StringComparison.OrdinalIgnoreCase);

    // ---------- POST /api/auth/local/start ----------

    public async Task<LocalAuthChallengeIssued> StartAsync(
        string? employeeCodeInput, string? password, HisStaffProvisioningService provisioning,
        CancellationToken cancellationToken)
    {
        var employeeCode = (employeeCodeInput ?? "").Trim();
        if (employeeCode.Length == 0 || employeeCode.Length > 64 ||
            employeeCode.Contains('\r') || employeeCode.Contains('\n') || employeeCode.Contains('\0'))
        {
            throw DomainException.BadRequest("invalid_employee_code", "A valid employee code is required");
        }

        var profile = await provisioning.ProvisionAsync(employeeCode, cancellationToken);
        if (!profile.LocalAuthEnabled || !profile.IsActive || profile.Email.Length == 0)
        {
            throw DomainException.Unauthorized("invalid_credentials", "Employee code or password is invalid");
        }

        var enrolling = profile.PasswordEnrollmentRequired || profile.PasswordHash is null;
        if (!enrolling &&
            (string.IsNullOrEmpty(password) ||
             !ScryptPasswordHasher.Verify(password, profile.PasswordHash!)))
        {
            throw DomainException.Unauthorized("invalid_credentials", "Employee code or password is invalid");
        }

        var code = CreateOtp();
        var expiresAt = DateTime.UtcNow.AddMinutes(OtpTtlMinutes);
        var challengeId = CreateChallengeId();

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var createChallenge = new NpgsqlCommand(
            """
            INSERT INTO "LocalAuthChallenge" (id, "userId", "otpHash", "expiresAt")
            VALUES ($1, $2, $3, $4)
            """, connection, transaction))
        {
            createChallenge.Parameters.AddWithValue(challengeId);
            createChallenge.Parameters.AddWithValue(profile.Id);
            createChallenge.Parameters.AddWithValue(OtpHash(code));
            createChallenge.Parameters.AddWithValue(expiresAt);
            await createChallenge.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var audit = new NpgsqlCommand(
            """
            INSERT INTO "LocalAuthEvent" ("userId", action, metadata)
            VALUES ($1, 'otp_sent', CAST($2 AS jsonb))
            """, connection, transaction))
        {
            audit.Parameters.AddWithValue(profile.Id);
            audit.Parameters.AddWithValue(System.Text.Json.JsonSerializer.Serialize(new
            {
                destinationLast4 = profile.Email[^Math.Min(4, profile.Email.Length)..],
            }));
            await audit.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        // Direct SMTP send (Node parity): an unavailable mail transport
        // surfaces as a centralized error rather than a usable challenge.
        await SendOtpEmailAsync(profile.Email,
            "GHE employee sign-in verification code",
            $"Your GHE verification code is {code}. It expires at {expiresAt.ToString("o", System.Globalization.CultureInfo.InvariantCulture)}.",
            cancellationToken);

        return new LocalAuthChallengeIssued(
            challengeId,
            expiresAt,
            $"••••{profile.Email[^Math.Min(4, profile.Email.Length)..]}");
    }

    // ---------- POST /api/auth/local/forgot-password ----------

    public async Task<LocalAuthResetRequested> ForgotPasswordAsync(
        string? employeeCodeInput, CancellationToken cancellationToken)
    {
        var employeeCode = (employeeCodeInput ?? "").Trim();
        var challengeId = CreateChallengeId();

        if (employeeCode.Length > 0 && employeeCode.Length <= 64 &&
            !employeeCode.Contains('\r') && !employeeCode.Contains('\n') && !employeeCode.Contains('\0'))
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            var user = await FindLocalAuthUserByEmployeeCodeAsync(connection, employeeCode, cancellationToken);
            if (user is not null && user.LocalAuthEnabled && user.IsActive && user.Email.Length > 0)
            {
                var code = CreateOtp();
                var expiresAt = DateTime.UtcNow.AddMinutes(OtpTtlMinutes);
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                await using (var createChallenge = new NpgsqlCommand(
                    """
                    INSERT INTO "LocalAuthChallenge" (id, "userId", "otpHash", purpose, "expiresAt")
                    VALUES ($1, $2, $3, $4, $5)
                    """, connection, transaction))
                {
                    createChallenge.Parameters.AddWithValue(challengeId);
                    createChallenge.Parameters.AddWithValue(user.Id);
                    createChallenge.Parameters.AddWithValue(OtpHash(code));
                    createChallenge.Parameters.AddWithValue(PurposePasswordReset);
                    createChallenge.Parameters.AddWithValue(expiresAt);
                    await createChallenge.ExecuteNonQueryAsync(cancellationToken);
                }

                await using (var audit = new NpgsqlCommand(
                    """
                    INSERT INTO "LocalAuthEvent" ("userId", action, metadata)
                    VALUES ($1, 'password_reset_otp_sent', CAST($2 AS jsonb))
                    """, connection, transaction))
                {
                    audit.Parameters.AddWithValue(user.Id);
                    audit.Parameters.AddWithValue(System.Text.Json.JsonSerializer.Serialize(new
                    {
                        destinationLast4 = user.Email[^Math.Min(4, user.Email.Length)..],
                    }));
                    await audit.ExecuteNonQueryAsync(cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);
                await SendOtpEmailAsync(user.Email,
                    "GHE password reset verification code",
                    $"Your GHE password reset code is {code}. It expires at {expiresAt.ToString("o", System.Globalization.CultureInfo.InvariantCulture)}.",
                    cancellationToken);
            }
        }

        // Anti-enumeration: the same response for eligible and ineligible codes.
        return new LocalAuthResetRequested(
            "If the employee account is eligible, a verification code has been sent.",
            challengeId);
    }

    // ---------- POST /api/auth/local/forgot-password/verify ----------

    public async Task<string> CompletePasswordResetAsync(
        string? challengeIdInput, string? code, string? newPassword, CancellationToken cancellationToken)
    {
        var challengeId = challengeIdInput ?? "";
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        long userId;
        string otpHash;
        DateTime expiresAt;
        int attempts;
        DateTime? consumedAt;
        string purpose;
        string email;
        string name;
        string role;
        bool localAuthEnabled;
        bool isActive;
        await using (var challenge = new NpgsqlCommand(
            """
            SELECT c."userId", c."otpHash", c."expiresAt", c.attempts, c."consumedAt",
                   c.purpose, u.email, u.name, u.role, u."localAuthEnabled", u."isActive"
            FROM "LocalAuthChallenge" c
            INNER JOIN "User" u ON u.id = c."userId"
            WHERE c.id = $1
            FOR UPDATE OF c, u
            """, connection, transaction))
        {
            challenge.Parameters.AddWithValue(challengeId);
            await using (var reader = await challenge.ExecuteReaderAsync(cancellationToken))
            {
                if (!await reader.ReadAsync(cancellationToken))
                {
                    throw DomainException.Unauthorized("invalid_code", "Invalid or expired verification code");
                }

                userId = reader.GetInt64(0);
                otpHash = reader.GetString(1);
                expiresAt = reader.GetDateTime(2);
                attempts = reader.GetInt32(3);
                consumedAt = Db.GetNullableDateTime(reader, 4);
                purpose = reader.GetString(5);
                email = Db.GetNullableString(reader, 6) ?? "";
                name = Db.GetNullableString(reader, 7) ?? "";
                role = Db.GetNullableString(reader, 8) ?? "";
                localAuthEnabled = reader.GetBoolean(9);
                isActive = reader.GetBoolean(10);
            }
        }

        if (!string.Equals(purpose, PurposePasswordReset, StringComparison.Ordinal) ||
            consumedAt.HasValue || expiresAt <= DateTime.UtcNow || attempts >= ResetMaxAttempts ||
            !localAuthEnabled || !isActive)
        {
            throw DomainException.Unauthorized("invalid_code", "Invalid or expired verification code");
        }

        await using (var update = new NpgsqlCommand(
            "UPDATE \"LocalAuthChallenge\" SET attempts = attempts + 1 WHERE id = $1", connection, transaction))
        {
            update.Parameters.AddWithValue(challengeId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!OtpMatches(code ?? "", otpHash))
        {
            await transaction.CommitAsync(cancellationToken);
            throw DomainException.Unauthorized("invalid_code", "Invalid or expired verification code");
        }

        string passwordHash;
        try
        {
            passwordHash = ScryptPasswordHasher.Hash(newPassword ?? "");
        }
        catch (ArgumentException)
        {
            await transaction.CommitAsync(cancellationToken);
            throw DomainException.BadRequest("invalid_password", "Password must be between 12 and 128 characters");
        }

        await using (var consume = new NpgsqlCommand(
            "UPDATE \"LocalAuthChallenge\" SET \"consumedAt\" = now() WHERE id = $1", connection, transaction))
        {
            consume.Parameters.AddWithValue(challengeId);
            await consume.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var setUser = new NpgsqlCommand(
            """
            UPDATE "User" SET "passwordHash" = $1, "passwordEnrollmentRequired" = false, "updatedAt" = now()
            WHERE id = $2 AND "localAuthEnabled" = true AND "isActive" = true
            """, connection, transaction))
        {
            setUser.Parameters.AddWithValue(passwordHash);
            setUser.Parameters.AddWithValue(userId);
            if (await setUser.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw DomainException.Unauthorized("invalid_code", "Invalid or expired verification code");
            }
        }

        await using (var audit = new NpgsqlCommand(
            "INSERT INTO \"LocalAuthEvent\" (\"userId\", action) VALUES ($1, 'password_reset_completed')",
            connection, transaction))
        {
            audit.Parameters.AddWithValue(userId);
            await audit.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return tokenIssuer.SignAccessToken(userId, email, name, role);
    }

    // ---------- POST /api/auth/local/verify ----------

    public async Task<LocalAuthVerifyResult> VerifyAsync(
        string? challengeIdInput, string? codeInput, CancellationToken cancellationToken)
    {
        var challengeId = challengeIdInput ?? "";
        var code = (codeInput ?? "").Trim();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        long userId;
        string otpHash;
        DateTime expiresAt;
        int attempts;
        DateTime? consumedAt;
        string purpose;
        string email;
        string name;
        string role;
        bool localAuthEnabled;
        bool isActive;
        bool enrollmentRequired;
        await using (var challenge = new NpgsqlCommand(
            """
            SELECT c."userId", c."otpHash", c."expiresAt", c.attempts, c."consumedAt", c.purpose,
                   u.email, u.name, u.role, u."localAuthEnabled", u."isActive",
                   u."passwordEnrollmentRequired", u."passwordHash" IS NULL
            FROM "LocalAuthChallenge" c
            INNER JOIN "User" u ON u.id = c."userId"
            WHERE c.id = $1
            FOR UPDATE OF c, u
            """, connection, transaction))
        {
            challenge.Parameters.AddWithValue(challengeId);
            await using (var reader = await challenge.ExecuteReaderAsync(cancellationToken))
            {
                if (!await reader.ReadAsync(cancellationToken))
                {
                    throw DomainException.Unauthorized("invalid_code", "Invalid or expired verification code");
                }

                userId = reader.GetInt64(0);
                otpHash = reader.GetString(1);
                expiresAt = reader.GetDateTime(2);
                attempts = reader.GetInt32(3);
                consumedAt = Db.GetNullableDateTime(reader, 4);
                purpose = reader.GetString(5);
                email = Db.GetNullableString(reader, 6) ?? "";
                name = Db.GetNullableString(reader, 7) ?? "";
                role = Db.GetNullableString(reader, 8) ?? "";
                localAuthEnabled = reader.GetBoolean(9);
                isActive = reader.GetBoolean(10);
                enrollmentRequired = reader.GetBoolean(11) || reader.GetBoolean(12);
            }
        }

        // Login verification must never consume a password-reset challenge.
        if (!string.Equals(purpose, PurposeLogin, StringComparison.Ordinal) ||
            consumedAt.HasValue || expiresAt <= DateTime.UtcNow || attempts >= LoginMaxAttempts ||
            !localAuthEnabled || !isActive)
        {
            throw DomainException.Unauthorized("invalid_code", "Invalid or expired verification code");
        }

        await using (var update = new NpgsqlCommand(
            "UPDATE \"LocalAuthChallenge\" SET attempts = attempts + 1 WHERE id = $1", connection, transaction))
        {
            update.Parameters.AddWithValue(challengeId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!OtpMatches(code, otpHash))
        {
            await using (var audit = new NpgsqlCommand(
                "INSERT INTO \"LocalAuthEvent\" (\"userId\", action) VALUES ($1, 'otp_failed')",
                connection, transaction))
            {
                audit.Parameters.AddWithValue(userId);
                await audit.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            throw DomainException.Unauthorized("invalid_code", "Invalid or expired verification code");
        }

        await using (var consume = new NpgsqlCommand(
            "UPDATE \"LocalAuthChallenge\" SET \"consumedAt\" = now() WHERE id = $1", connection, transaction))
        {
            consume.Parameters.AddWithValue(challengeId);
            await consume.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var verified = new NpgsqlCommand(
            "INSERT INTO \"LocalAuthEvent\" (\"userId\", action) VALUES ($1, 'otp_verified')",
            connection, transaction))
        {
            verified.Parameters.AddWithValue(userId);
            await verified.ExecuteNonQueryAsync(cancellationToken);
        }

        if (enrollmentRequired)
        {
            await transaction.CommitAsync(cancellationToken);
            return new LocalAuthVerifyResult(true, challengeId, null);
        }

        var token = tokenIssuer.SignAccessToken(userId, email, name, role);
        await transaction.CommitAsync(cancellationToken);
        return new LocalAuthVerifyResult(false, null, token);
    }

    // ---------- POST /api/auth/local/enroll ----------

    public async Task<string> EnrollAsync(
        string? enrollmentToken, string? newPassword, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(enrollmentToken) || string.IsNullOrWhiteSpace(newPassword))
        {
            throw DomainException.BadRequest("invalid_enrollment", "Enrollment token and new password are required");
        }

        string passwordHash;
        try
        {
            passwordHash = ScryptPasswordHasher.Hash(newPassword);
        }
        catch (ArgumentException)
        {
            throw DomainException.BadRequest("invalid_password", "Password must be between 12 and 128 characters");
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        long? userId = null;
        string? email = null;
        string? name = null;
        string? role = null;
        await using (var challenge = new NpgsqlCommand(
            """
            SELECT u.id, u.email, u.name, u.role, u."localAuthEnabled", u."isActive",
                   (u."passwordEnrollmentRequired" OR u."passwordHash" IS NULL),
                   c."consumedAt", c.purpose
            FROM "LocalAuthChallenge" c
            INNER JOIN "User" u ON u.id = c."userId"
            WHERE c.id = $1
            FOR UPDATE OF c, u
            """, connection, transaction))
        {
            challenge.Parameters.AddWithValue(enrollmentToken);
            await using var reader = await challenge.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw DomainException.Unauthorized("invalid_enrollment", "Invalid enrollment token");
            }

            userId = reader.GetInt64(0);
            email = Db.GetNullableString(reader, 1);
            name = Db.GetNullableString(reader, 2);
            role = Db.GetNullableString(reader, 3);
            var localAuthEnabled = reader.GetBoolean(4);
            var isActive = reader.GetBoolean(5);
            var enrollmentRequired = reader.GetBoolean(6);
            var consumed = !reader.IsDBNull(7);
            var purpose = reader.GetString(8);

            if (!consumed || !enrollmentRequired || !localAuthEnabled || !isActive ||
                !string.Equals(purpose, PurposeLogin, StringComparison.Ordinal))
            {
                throw DomainException.Unauthorized("invalid_enrollment", "Invalid enrollment token");
            }
        }

        await using (var setUser = new NpgsqlCommand(
            """
            UPDATE "User" SET "passwordHash" = $1, "passwordEnrollmentRequired" = false, "updatedAt" = now() WHERE id = $2
              AND ("passwordEnrollmentRequired" = true OR "passwordHash" IS NULL)
              AND "localAuthEnabled" = true AND "isActive" = true
            RETURNING id, email, name, role
            """, connection, transaction))
        {
            setUser.Parameters.AddWithValue(passwordHash);
            setUser.Parameters.AddWithValue(userId!.Value);
            await using var reader = await setUser.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw DomainException.Unauthorized("invalid_enrollment", "Invalid enrollment token");
            }

            email = reader.GetString(1);
            name = reader.GetString(2);
            role = reader.GetString(3);
        }

        await using (var audit = new NpgsqlCommand(
            "INSERT INTO \"LocalAuthEvent\" (\"userId\", action) VALUES ($1, 'password_enrolled')",
            connection, transaction))
        {
            audit.Parameters.AddWithValue(userId!.Value);
            await audit.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return tokenIssuer.SignAccessToken(userId.Value, email!, name!, role!);
    }

    // ---------- helpers ----------

    private sealed record LocalUserRow(
        long Id, string Email, bool LocalAuthEnabled, bool IsActive);

    private async Task<LocalUserRow?> FindLocalAuthUserByEmployeeCodeAsync(
        NpgsqlConnection connection, string employeeCode, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT id, email, "localAuthEnabled", "isActive"
            FROM "User"
            WHERE lower("teamMemberNumber") = lower($1) AND "localAuthEnabled" = true AND "isActive" = true
            LIMIT 2
            """, connection);
        command.Parameters.AddWithValue(employeeCode);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var row = new LocalUserRow(reader.GetInt64(0), Db.GetNullableString(reader, 1) ?? "", reader.GetBoolean(2), reader.GetBoolean(3));
        // Codes are unique only within an organization. If active local
        // accounts share a code across organizations, fail closed instead of
        // choosing one.
        if (await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return row;
    }

    private static string CreateOtp() =>
        RandomNumberGenerator.GetInt32(100000, 1000000)
            .ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string CreateChallengeId() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string OtpHash(string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))).ToLowerInvariant();

    private static bool OtpMatches(string code, string expectedHash) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(code)),
            Convert.FromHexString(expectedHash));

    private async Task SendOtpEmailAsync(string to, string subject, string body, CancellationToken cancellationToken)
    {
        var host = Environment.GetEnvironmentVariable("SMTP_HOST");
        var from = Environment.GetEnvironmentVariable("SMTP_FROM");
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(from))
        {
            throw DomainException.Unavailable("smtp_unconfigured", "Email delivery is not configured");
        }

        var sender = new SmtpEmailSender(new EnvConfiguration());
        var failure = await sender.SendAsync(to, subject, body, cancellationToken);
        if (failure is not null)
        {
            throw DomainException.Unavailable("smtp_send_failed", "Verification code delivery failed");
        }
    }
}

public sealed record LocalAuthChallengeIssued(string ChallengeId, DateTime ExpiresAt, string EmailHint);

public sealed record LocalAuthResetRequested(string Message, string ChallengeId);

public sealed record LocalAuthVerifyResult(bool EnrollmentRequired, string? EnrollmentToken, string? AccessToken);
