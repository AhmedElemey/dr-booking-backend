using System.Security.Cryptography;
using System.Text;

using Microsoft.Extensions.Options;

using Moonlight.Api.Common;

namespace Moonlight.Api.Console.Auth;

/// <summary>
/// Keeps the authenticator secret unreadable in the database. The key comes from the console key, not from the data
/// protection key ring, because that ring lives on the instance's disk and would make every secret unreadable after a
/// deploy. Rotating the console key therefore means the enrolled authenticators have to be set up again.
/// </summary>
public sealed class ConsoleSecretProtector
{
    private readonly byte[] _key;

    public ConsoleSecretProtector(IOptions<ConsoleOptions> options)
    {
        _key = SHA256.HashData(Encoding.UTF8.GetBytes(options.Value.JwtKey));
    }

    public string Protect(string secret)
    {
        var nonce = RandomNumberGenerator.GetBytes(AesGcm.NonceByteSizes.MaxSize);
        var plain = Encoding.UTF8.GetBytes(secret);
        var cipher = new byte[plain.Length];
        var tag = new byte[AesGcm.TagByteSizes.MaxSize];
        using var aes = new AesGcm(_key, tag.Length);
        aes.Encrypt(nonce, plain, cipher, tag);
        return Convert.ToBase64String([.. nonce, .. cipher, .. tag]);
    }

    public bool TryUnprotect(string protectedSecret, out string secret)
    {
        secret = "";
        try
        {
            var bytes = Convert.FromBase64String(protectedSecret);
            var nonce = bytes.AsSpan(0, AesGcm.NonceByteSizes.MaxSize);
            var tag = bytes.AsSpan(bytes.Length - AesGcm.TagByteSizes.MaxSize);
            var cipher = bytes.AsSpan(nonce.Length, bytes.Length - nonce.Length - tag.Length);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(_key, tag.Length);
            aes.Decrypt(nonce, cipher, tag, plain);
            secret = Encoding.UTF8.GetString(plain);
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        {
            return false;
        }
    }
}
