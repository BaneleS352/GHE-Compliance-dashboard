using Backend.Crypto;

namespace Tests.Unit;

/// <summary>
/// Cross-language compatibility for the local-auth password format
/// (`scrypt$salt$hash`, Node crypto.scrypt defaults N=16384/r=8/p=1).
/// The first vector was produced by Node's crypto.scryptSync; any drift in
/// the RFC 7914 implementation must fail loudly here, because local-auth
/// verification against existing nonproduction hashes depends on it.
/// </summary>
[Category("Unit")]
public sealed class ScryptPasswordHasherTests
{
    private const string VectorSalt = "0123456789abcdef";
    private const string VectorPassword = "correct horse battery staple";
    private const string VectorDerived = "tjK03tRvEjqCcPwmgtddMkgjlXrk8U_b9rIvfeBMKCcxlckVogBtTKwjk3CpCcSQhX0X2CBkh7x8-hWN0EaASQ";

    [Test]
    public void Derive_matches_node_scrypt_vector()
    {
        var salt = System.Text.Encoding.UTF8.GetBytes(VectorSalt);
        var derived = ScryptPasswordHasher.Derive(VectorPassword, salt, 64);
        Assert.That(Convert.ToHexString(derived).ToLowerInvariant(), Is.EqualTo(
            Convert.ToHexString(FromBase64Url(VectorDerived)).ToLowerInvariant()));
    }

    [Test]
    public void Verify_accepts_a_node_generated_hash()
    {
        var encoded = $"scrypt${VectorSaltToBase64Url()}${VectorDerived}";
        Assert.That(ScryptPasswordHasher.Verify(VectorPassword, encoded), Is.True);
    }

    [Test]
    public void Verify_rejects_wrong_password_and_tampered_hashes()
    {
        var encoded = $"scrypt${VectorSaltToBase64Url()}${VectorDerived}";
        Assert.That(ScryptPasswordHasher.Verify("wrong password entirely", encoded), Is.False);
        Assert.That(ScryptPasswordHasher.Verify(VectorPassword, $"scrypt$bad${VectorDerived}"), Is.False);
        Assert.That(ScryptPasswordHasher.Verify(VectorPassword, "md5$abc$def"), Is.False);
        Assert.That(ScryptPasswordHasher.Verify(VectorPassword, "garbage"), Is.False);
    }

    [Test]
    public void Hash_round_trips_with_the_node_format()
    {
        var encoded = ScryptPasswordHasher.Hash("a-very-long-password-1234");
        Assert.Multiple(() =>
        {
            Assert.That(encoded.StartsWith("scrypt$", StringComparison.Ordinal), Is.True);
            Assert.That(ScryptPasswordHasher.Verify("a-very-long-password-1234", encoded), Is.True);
            Assert.That(ScryptPasswordHasher.Verify("a-very-long-password-1235", encoded), Is.False);
        });
    }

    [TestCase("short12")]
    [TestCase("")]
    public void Hash_rejects_passwords_below_the_policy(string password)
    {
        Assert.Throws<ArgumentException>(() => ScryptPasswordHasher.Hash(password));
    }

    private static string VectorSaltToBase64Url() =>
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(VectorSalt)).TrimEnd('=')
            .Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded.PadRight(padded.Length + ((4 - padded.Length % 4) % 4), '='));
    }
}
// SCRYPT-NUDGE-1
// SCRYPT-NUDGE-7
// SCRYPT-NUDGE-8
// SCRYPT-NUDGE-9
// SCRYPT-NUDGE-10
// SCRYPT-NUDGE-11
// SCRYPT-NUDGE-12
// SCRYPT-NUDGE-13
// SCRYPT-NUDGE-14
