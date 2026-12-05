using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Common;
using Moonlight.Api.Console.Auth;
using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Tests;

// The console's first account is seeded by the API itself, in every environment and not only where demo data is seeded.
// Its own database: "no platform admin has a password" is a fact about the whole platform, so a shared database with
// admins from other tests would answer the question before this test asks it.
public sealed class ConsoleBootstrapFixture : IAsyncLifetime
{
    private readonly PostgresFixture _db = new();

    public MoonlightApiFactory Factory { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _db.InitializeAsync();
        Factory = new MoonlightApiFactory(_db.ConnectionString);
    }

    public async Task DisposeAsync()
    {
        await Factory.DisposeAsync();
        await _db.DisposeAsync();
    }
}

public class ConsoleBootstrapTests(ConsoleBootstrapFixture fixture) : IClassFixture<ConsoleBootstrapFixture>
{
    private static readonly Microsoft.Extensions.Logging.ILogger Logger =
        Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    private static string NewPhone() => "+2010000" + Random.Shared.Next(10000, 99999);

    [Fact]
    public async Task The_first_admin_is_seeded_and_a_password_chosen_later_is_never_overwritten()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
        var phone = NewPhone();
        var email = phone.TrimStart('+') + "@console.test";

        await ConsoleBootstrap.EnsureAsync(context, email, "bootstrap-password-1", phone, fixture.Factory.Clock, Logger);
        // Tracked on purpose: the seeding above already put this account in the context, and a second instance of the
        // same row cannot be attached to it.
        var admin = await context.Users.FirstAsync(u => u.Email == email);
        Assert.Equal(UserRole.PlatformAdmin, admin.Role);
        Assert.True(PasswordHash.Verify("bootstrap-password-1", admin.PasswordHash));

        // The admin changes the password in the console; a restart must not put the configured one back.
        admin.PasswordHash = PasswordHash.Create("changed-in-the-console");
        await context.SaveChangesAsync();

        await ConsoleBootstrap.EnsureAsync(context, email, "bootstrap-password-1", phone, fixture.Factory.Clock, Logger);
        var again = await context.Users.AsNoTracking().FirstAsync(u => u.Id == admin.Id);
        Assert.True(PasswordHash.Verify("changed-in-the-console", again.PasswordHash));
    }

    // Twelve characters is the floor for a console password, and a configured one that is shorter is refused instead of
    // seeded: a short password on the account that reaches every clinic is not a small thing.
    [Fact]
    public async Task A_configured_password_shorter_than_twelve_characters_is_refused()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
        var phone = NewPhone();
        var email = phone.TrimStart('+') + "@console.test";

        await ConsoleBootstrap.EnsureAsync(context, email, "short", phone, fixture.Factory.Clock, Logger);

        Assert.False(await context.Users.AsNoTracking().AnyAsync(u => u.Email == email));
    }

    [Fact]
    public async Task With_no_email_or_password_configured_nothing_is_seeded()
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();

        var phone = NewPhone();
        var email = phone.TrimStart('+') + "@console.test";

        await ConsoleBootstrap.EnsureAsync(context, "  ", "bootstrap-password-1", phone, fixture.Factory.Clock, Logger);

        // Its own account, not "no platform admin anywhere": other tests in this class create admins, so a database-wide
        // assertion would only hold if this test happened to run first.
        Assert.False(await context.Users.AsNoTracking().AnyAsync(u => u.Email == email));
        Assert.False(await context.Users.AsNoTracking().AnyAsync(u => u.Phone == phone));
    }
}
