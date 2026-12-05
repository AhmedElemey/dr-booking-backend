using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Moonlight.Api.Common;

// RFC 6238 time-based one-time passwords, written here rather than pulled in as a package so the console's second
// factor is a few dozen lines we can read and test against the RFC's own vectors.
public static class Totp
{
    public const int Digits = 6;
    public const int StepSeconds = 30;

    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>A fresh 160-bit secret in the Base32 form authenticator apps expect.</summary>
    public static string NewSecret() => Base32Encode(RandomNumberGenerator.GetBytes(20));

    /// <summary>The code for one moment, six digits, changing every thirty seconds.</summary>
    public static string Code(byte[] key, DateTimeOffset at)
    {
        Span<byte> counter = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(counter, at.ToUnixTimeSeconds() / StepSeconds);
        Span<byte> hash = stackalloc byte[20];
        HMACSHA1.HashData(key, counter, hash);

        // The last nibble of the hash says where to read four bytes from, the standard's dynamic truncation.
        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24)
            | (hash[offset + 1] << 16)
            | (hash[offset + 2] << 8)
            | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The step this code belongs to, or null when it belongs to none. The caller keeps the step so the same code
    /// cannot be presented twice inside the thirty seconds it is valid for.
    /// </summary>
    public static long? MatchStep(byte[] key, string? code, DateTimeOffset now, int window = 1)
    {
        if (code is null || code.Length != Digits || !code.All(char.IsAsciiDigit))
        {
            return null;
        }

        var current = now.ToUnixTimeSeconds() / StepSeconds;
        var given = Encoding.ASCII.GetBytes(code);
        for (var offset = -window; offset <= window; offset++)
        {
            var step = current + offset;
            var expected = Encoding.ASCII.GetBytes(Code(key, DateTimeOffset.FromUnixTimeSeconds(step * StepSeconds)));
            if (CryptographicOperations.FixedTimeEquals(expected, given))
            {
                return step;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether the code belongs to this secret, allowing one step either side so a slightly slow phone still signs in.
    /// </summary>
    public static bool Verify(byte[] key, string? code, DateTimeOffset now, int window = 1) =>
        MatchStep(key, code, now, window) is not null;

    /// <summary>The otpauth:// link an authenticator app reads out of the QR image.</summary>
    public static string OtpAuthUri(string issuer, string account, string secret) =>
        $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(account)}"
        + $"?secret={secret}&issuer={Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits={Digits}&period={StepSeconds}";

    public static string Base32Encode(ReadOnlySpan<byte> bytes)
    {
        var output = new StringBuilder((bytes.Length * 8 / 5) + 1);
        var buffer = 0;
        var bits = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                output.Append(Alphabet[(buffer >> (bits - 5)) & 0x1F]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            output.Append(Alphabet[(buffer << (5 - bits)) & 0x1F]);
        }

        return output.ToString();
    }

    public static byte[] Base32Decode(string secret)
    {
        var clean = secret.Trim().Replace(" ", "", StringComparison.Ordinal).TrimEnd('=').ToUpperInvariant();
        var bytes = new List<byte>(clean.Length * 5 / 8);
        var buffer = 0;
        var bits = 0;
        foreach (var c in clean)
        {
            var value = Alphabet.IndexOf(c, StringComparison.Ordinal);
            if (value < 0)
            {
                throw new FormatException("The secret is not Base32.");
            }

            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits >= 8)
            {
                bytes.Add((byte)((buffer >> (bits - 8)) & 0xFF));
                bits -= 8;
            }
        }

        return [.. bytes];
    }
}
