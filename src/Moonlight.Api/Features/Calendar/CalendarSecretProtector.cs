using System.Security.Cryptography;
using System.Text;

using Microsoft.Extensions.Options;

namespace Moonlight.Api.Features.Calendar;

/// <summary>
/// Keeps a doctor's Google refresh token unreadable in the database, and signs the short-lived state that carries a
/// started connection from the connect call to Google and back.
/// The key comes from <c>Calendar:SecretKey</c> when it is set, and otherwise from <c>Jwt:Key</c>, which every
/// deployment already has: a new secret in Render would have meant the feature could not be switched on without a
/// deploy of its own. The two uses are separated by a purpose string, so the same key never produces the same bytes
/// for a token and for a state.
/// Rotating <c>Jwt:Key</c> makes the stored tokens unreadable, which is not a data loss: every connection then answers
/// broken and the doctor connects again, and the events already written stay in his calendar.
/// </summary>
public sealed class CalendarSecretProtector
{
    private const string TokenPurpose = "dr-booking:doctor-calendar:token:v1";

    private const string StatePurpose = "dr-booking:doctor-calendar:state:v1";

    private readonly byte[] _tokenKey;

    private readonly byte[] _stateKey;

    public CalendarSecretProtector(IOptions<CalendarOptions> options, IConfiguration configuration)
    {
        var secret = options.Value.SecretKey;
        if (string.IsNullOrWhiteSpace(secret))
        {
            secret = configuration["Jwt:Key"];
        }

        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new InvalidOperationException("The calendar needs a key: set Calendar:SecretKey or Jwt:Key.");
        }

        _tokenKey = SHA256.HashData(Encoding.UTF8.GetBytes($"{TokenPurpose}:{secret}"));
        _stateKey = SHA256.HashData(Encoding.UTF8.GetBytes($"{StatePurpose}:{secret}"));
    }

    public string Protect(string value)
    {
        var nonce = RandomNumberGenerator.GetBytes(AesGcm.NonceByteSizes.MaxSize);
        var plain = Encoding.UTF8.GetBytes(value);
        var cipher = new byte[plain.Length];
        var tag = new byte[AesGcm.TagByteSizes.MaxSize];
        using var aes = new AesGcm(_tokenKey, tag.Length);
        aes.Encrypt(nonce, plain, cipher, tag);
        return Convert.ToBase64String([.. nonce, .. cipher, .. tag]);
    }

    public bool TryUnprotect(string protectedValue, out string value)
    {
        value = "";
        try
        {
            var bytes = Convert.FromBase64String(protectedValue);
            var nonce = bytes.AsSpan(0, AesGcm.NonceByteSizes.MaxSize);
            var tag = bytes.AsSpan(bytes.Length - AesGcm.TagByteSizes.MaxSize);
            var cipher = bytes.AsSpan(nonce.Length, bytes.Length - nonce.Length - tag.Length);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(_tokenKey, tag.Length);
            aes.Decrypt(nonce, cipher, tag, plain);
            value = Encoding.UTF8.GetString(plain);
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Signs a state payload. The signature is what makes the callback safe to answer without a session.</summary>
    public string Sign(string payload) =>
        Base64Url(HMACSHA256.HashData(_stateKey, Encoding.UTF8.GetBytes(payload)));

    /// <summary>True when the signature is the one this server wrote for this payload.</summary>
    public bool Verify(string payload, string signature)
    {
        if (string.IsNullOrEmpty(signature))
        {
            return false;
        }

        try
        {
            var expected = HMACSHA256.HashData(_stateKey, Encoding.UTF8.GetBytes(payload));
            var given = FromBase64Url(signature);
            return CryptographicOperations.FixedTimeEquals(expected, given);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string value)
    {
        var text = value.Replace('-', '+').Replace('_', '/');
        text = text.PadRight(text.Length + (4 - (text.Length % 4)) % 4, '=');
        return Convert.FromBase64String(text);
    }
}
