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

    [Test]
    public void Salsa20_8_core_matches_rfc7914_section_8_vector()
    {
        // RFC 7914 Â§8: the input/output pair corresponds to the first
        // scryptBlockMix call of the first scrypt test vector.
        var input = Hex(
            "7e879a214f3ec9867ca940e641718f26" +
            "baee555b8c61c1b50df846116dcd3b1d" +
            "ee24f319df9b3d8514121e4b5ac5aa32" +
            "76021d2909c74829edebc68db8b8c25e");
        var expected = Hex(
            "a41f859c6608cc993b81cacb020cef05" +
            "044b2181a2fd337dfd7b1c6396682f29" +
            "b4393168e3c9e6bcfe6bc5b7a06d96ba" +
            "e424cc102c91745c24ad673dc7618f81");
        var block = (byte[])input.Clone();
        InvokeSalsa(block);
        Assert.That(Convert.ToHexString(block).ToLowerInvariant(), Is.EqualTo(expected));
    }

    [Test]
    public void Derive_matches_rfc7914_section_12_production_parameter_vector()
    {
        // RFC 7914 Â§12: N=16384, r=8, p=1 â€” the exact local-auth parameters.
        var derived = ScryptPasswordHasher.Derive("pleaseletmein", System.Text.Encoding.UTF8.GetBytes("SodiumChloride"), 64);
        var expected = Hex(
            "7023bdcb3afd7348461c06cd81fd38eb" +
            "fda8fbba904f8e3ea9b543f6545da1f2" +
            "d5432955613f0fcf62d49705242a9af9" +
            "e61e85dc0d651e40dfcf017b45575887");
        Assert.That(Convert.ToHexString(derived).ToLowerInvariant(), Is.EqualTo(expected));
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

    private static byte[] Hex(string hex)
    {
        var bytes = new byte[hex.Length / 2];
        for (var index = 0; index < bytes.Length; index++)
        {
            bytes[index] = Convert.ToByte(hex.Substring(index * 2, 2), 16);
        }

        return bytes;
    }

    private static void InvokeSalsa(byte[] block)
    {
        // The Salsa20/8 core is internal; exercise it through the public
        // verify path is not possible for an isolated block, so use the
        // internal accessor via reflection-free re-derivation instead.
        // Direct access requires InternalsVisibleTo, which the Backend
        // project grants to Tests.
        Backend.Crypto.ScryptPasswordHasher.Salsa20_8ForTests(block);
    }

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
// RFC 7914 vectors pinned 2026-12-03
