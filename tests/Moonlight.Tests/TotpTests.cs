using Moonlight.Api.Common;

namespace Moonlight.Tests;

// The RFC 6238 vectors, truncated to the six digits the console uses, plus the window and the app link.
public class TotpTests
{
    private static readonly byte[] Secret = "12345678901234567890"u8.ToArray();

    [Theory]
    [InlineData(59L, "287082")]
    [InlineData(1111111109L, "081804")]
    [InlineData(1111111111L, "050471")]
    [InlineData(1234567890L, "005924")]
    [InlineData(2000000000L, "279037")]
    [InlineData(20000000000L, "353130")]
    public void The_codes_match_the_rfc_vectors(long unix, string expected)
    {
        Assert.Equal(expected, Totp.Code(Secret, DateTimeOffset.FromUnixTimeSeconds(unix)));
    }

    [Fact]
    public void One_step_either_side_still_verifies_and_anything_else_does_not()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1234567890);
        var code = Totp.Code(Secret, now);

        Assert.True(Totp.Verify(Secret, code, now.AddSeconds(-25)));
        Assert.True(Totp.Verify(Secret, code, now.AddSeconds(25)));
        Assert.False(Totp.Verify(Secret, code, now.AddSeconds(90)));
        Assert.False(Totp.Verify(Secret, "12345", now));
        Assert.False(Totp.Verify(Secret, null, now));
    }

    [Fact]
    public void A_generated_secret_survives_base32_and_the_app_link_carries_it()
    {
        var secret = Totp.NewSecret();

        Assert.Equal(32, secret.Length);
        Assert.Equal(20, Totp.Base32Decode(secret).Length);

        var uri = Totp.OtpAuthUri("Dr booking", "0100", secret);

        Assert.StartsWith("otpauth://totp/Dr%20booking:0100?secret=", uri, StringComparison.Ordinal);
        Assert.Contains("digits=6", uri, StringComparison.Ordinal);
        Assert.Contains("period=30", uri, StringComparison.Ordinal);
    }
}
