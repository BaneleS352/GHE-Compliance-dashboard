using System.Security.Cryptography;

namespace Backend.Crypto;

/// <summary>
/// RFC 7914 scrypt password hashing, byte-compatible with the Node
/// `localAuth` format `scrypt$&lt;base64url salt&gt;$&lt;base64url derived key&gt;`
/// (N=16384, r=8, p=1 — Node's crypto.scrypt defaults). Local employee
/// authentication is nonproduction-only (plan §Stage 1). Every primitive
/// follows the RFC exactly: PBKDF2-HMAC-SHA256, Salsa20/8 Core, BlockMix over
/// 2r 64-byte blocks, ROMix with the little-endian Integerify.
/// </summary>
public static class ScryptPasswordHasher
{
    private const int KeyLength = 64;
    private const int SaltLength = 16;
    private const int N = 16384;
    private const int R = 8;
    private const int P = 1;
    public const int MinPasswordLength = 12;
    public const int MaxPasswordLength = 128;

    public static string Hash(string password)
    {
        if (password.Length is < MinPasswordLength or > MaxPasswordLength)
        {
            throw new ArgumentException("Password must be between 12 and 128 characters", nameof(password));
        }

        var salt = RandomNumberGenerator.GetBytes(SaltLength);
        var derived = Derive(password, salt, KeyLength);
        return $"scrypt${ToBase64Url(salt)}${ToBase64Url(derived)}";
    }

    public static bool Verify(string password, string encoded)
    {
        var parts = encoded.Split('$');
        if (parts.Length != 3 || parts[0] != "scrypt" || parts[1].Length == 0 || parts[2].Length == 0)
        {
            return false;
        }

        try
        {
            var salt = FromBase64Url(parts[1]);
            var expected = FromBase64Url(parts[2]);
            var actual = Derive(password, salt, expected.Length);
            return CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    internal static byte[] Derive(string password, byte[] salt, int keyLength)
    {
        var passwordBytes = System.Text.Encoding.UTF8.GetBytes(password);

        // RFC 7914 §6 step 1: B = PBKDF2-HMAC-SHA256(P, S, 1, p * 128 * r).
        var working = Rfc2898DeriveBytes.Pbkdf2(passwordBytes, salt, 1, HashAlgorithmName.SHA256, 128 * R * P);

        // RFC 7914 §6 step 2: each block through scryptROMix.
        for (var block = 0; block < P; block++)
        {
            Romix(working.AsSpan(block * 128 * R, 128 * R));
        }

        // RFC 7914 §6 step 3 (missing from the first implementation):
        // DK = PBKDF2-HMAC-SHA256(P, B, 1, dkLen) over the ROMix output.
        return Rfc2898DeriveBytes.Pbkdf2(passwordBytes, working, 1, HashAlgorithmName.SHA256, keyLength);
    }

    private static void Romix(Span<byte> buffer)
    {
        var v = new byte[N][];
        for (var round = 0; round < N; round++)
        {
            var snapshot = new byte[buffer.Length];
            buffer.CopyTo(snapshot);
            v[round] = snapshot;
            BlockMix(buffer, R);
        }

        for (var round = 0; round < N; round++)
        {
            // Integerify(X) = X_{2r-1} interpreted as a little-endian u64;
            // N is a power of two, so the modulo is a mask.
            var j = (int)(BitConverter.ToUInt64(buffer.Slice(64 * (2 * R - 1), 8)) & (N - 1));
            var snapshot = v[j];
            for (var k = 0; k < 2 * R; k++)
            {
                for (var index = 0; index < 64; index++)
                {
                    buffer[k * 64 + index] ^= snapshot[k * 64 + index];
                }
            }

            BlockMix(buffer, R);
        }
    }

    /// <summary>RFC 7914 §5 scryptBlockMix over 2r 64-byte Salsa20 blocks.</summary>
    private static void BlockMix(Span<byte> buffer, int r)
    {
        Span<byte> blockCopy = stackalloc byte[64];
        Span<byte> x = stackalloc byte[64];
        Span<byte> y = stackalloc byte[buffer.Length];

        buffer.Slice(64 * (2 * R - 1), 64).CopyTo(x);

        for (var i = 0; i < 2 * R; i += 2)
        {
            buffer.Slice(i * 64, 64).CopyTo(blockCopy);
            Xor(blockCopy, x);
            Salsa20_8(blockCopy);
            // RFC 7914 §4 step 2: X = Salsa(T) — X must carry the Salsa
            // result into the next iteration (this update was missing in the
            // first implementation, which kept X fixed at B[2r-1]).
            blockCopy.CopyTo(x);
            blockCopy.CopyTo(y.Slice((i / 2) * 64, 64));

            buffer.Slice((i + 1) * 64, 64).CopyTo(blockCopy);
            Xor(blockCopy, x);
            Salsa20_8(blockCopy);
            blockCopy.CopyTo(x);
            blockCopy.CopyTo(y.Slice((R + i / 2) * 64, 64));
        }

        y.CopyTo(buffer);
    }

    /// <summary>RFC 7914 §3 Salsa20/8 Core (block = 64-byte input/output).</summary>
    private static void Salsa20_8(Span<byte> block)
    {
        Span<uint> state = stackalloc uint[16];
        Span<uint> original = stackalloc uint[16];
        for (var index = 0; index < 16; index++)
        {
            state[index] = original[index] = BitConverter.ToUInt32(block.Slice(index * 4, 4));
        }

        // Salsa20/8 = 8 rounds total: the RFC loop `for (i = 8; i > 0; i -= 2)`
        // executes the column+row pair 4 times.
        for (var round = 0; round < 4; round++)
        {
            // ColumnRound.
            QuarterRound(state, 0, 4, 8, 12);
            QuarterRound(state, 5, 9, 13, 1);
            QuarterRound(state, 10, 14, 2, 6);
            QuarterRound(state, 15, 3, 7, 11);
            // RowRound.
            QuarterRound(state, 0, 1, 2, 3);
            QuarterRound(state, 5, 6, 7, 4);
            QuarterRound(state, 10, 11, 8, 9);
            QuarterRound(state, 15, 12, 13, 14);
        }

        for (var index = 0; index < 16; index++)
        {
            state[index] += original[index];
            var word = BitConverter.GetBytes(state[index]);
            for (var byteIndex = 0; byteIndex < 4; byteIndex++)
            {
                block[index * 4 + byteIndex] = word[byteIndex];
            }
        }
    }

    /// <summary>Salsa20 QuarterRound(a,b,c,d) per the Salsa20 spec §3:
    /// b ^= rotl(a + d, 7); c ^= rotl(b + a, 9); d ^= rotl(c + b, 13);
    /// a ^= rotl(d + c, 18) — note the sums include the updated operand.</summary>
    private static void QuarterRound(Span<uint> s, int a, int b, int c, int d)
    {
        s[b] ^= RotateLeft(s[a] + s[d], 7);
        s[c] ^= RotateLeft(s[b] + s[a], 9);
        s[d] ^= RotateLeft(s[c] + s[b], 13);
        s[a] ^= RotateLeft(s[d] + s[c], 18);
    }

    private static uint RotateLeft(uint value, int count) =>
        (value << count) | (value >> (32 - count));

    private static void Xor(Span<byte> target, ReadOnlySpan<byte> other)
    {
        for (var index = 0; index < target.Length; index++)
        {
            target[index] ^= other[index];
        }
    }

    /// <summary>Test-only seam for the RFC 7914 §8 Salsa20/8 core vector
    /// (Tests assembly holds InternalsVisibleTo).</summary>
    internal static void Salsa20_8ForTests(byte[] block)
    {
        Salsa20_8(block);
    }

    private static string ToBase64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded.PadRight(padded.Length + ((4 - padded.Length % 4) % 4), '='));
    }
}
