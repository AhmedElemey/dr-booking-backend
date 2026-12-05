using Microsoft.Extensions.Options;

using Moonlight.Api.Common;
using Moonlight.Api.Console.Auth;

namespace Moonlight.Tests;

// The authenticator secret is unreadable at rest, and a key change makes it unreadable rather than wrong.
public class ConsoleSecretProtectorTests
{
    private static ConsoleSecretProtector Protector(string key) =>
        new(Options.Create(new ConsoleOptions { SecretKey = key }));

    [Fact]
    public void TheSecretComesBack()
    {
        var protector = Protector("console-test-key");

        var protectedSecret = protector.Protect("JBSWY3DPEHPK3PXP");

        Assert.True(protector.TryUnprotect(protectedSecret, out var secret));
        Assert.Equal("JBSWY3DPEHPK3PXP", secret);
    }

    [Fact]
    public void TheStoredValueDoesNotCarryTheSecret()
    {
        var protectedSecret = Protector("console-test-key").Protect("JBSWY3DPEHPK3PXP");

        Assert.DoesNotContain("JBSWY3DPEHPK3PXP", protectedSecret, StringComparison.Ordinal);
    }

    [Fact]
    public void AnotherKeyCannotReadIt()
    {
        var protectedSecret = Protector("console-test-key").Protect("JBSWY3DPEHPK3PXP");

        Assert.False(Protector("another-console-key").TryUnprotect(protectedSecret, out _));
    }

    [Fact]
    public void AGarbledValueIsRefusedRatherThanThrowing()
    {
        Assert.False(Protector("console-test-key").TryUnprotect("not-a-protected-secret", out _));
    }
}
