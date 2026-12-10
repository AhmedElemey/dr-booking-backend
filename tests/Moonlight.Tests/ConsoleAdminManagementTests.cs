using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Common;
using Moonlight.Api.Console.Auth;
using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Tests;

// The console's own accounts: who may open it, and the second factor of the account already inside. Every route here
// answers behind a console session, and none of them ever returns a password hash or an authenticator secret.
public class ConsoleAdminManagementTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private const string Password = "console-test-password";

    private static string NewPhone() => "+2010000" + Random.Shared.Next(10000, 99999);

    private static string EmailFor(string phone) => phone.TrimStart('+') + "@console.test";

    private static async Task<string> AddAdminAsync(MoonlightApiFactory factory, string phone)
    {
        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
        context.Users.Add(new User
        {
            Phone = phone,
            FullName = "Console admin",
            Role = UserRole.PlatformAdmin,
            CreatedAt = DateTime.UtcNow,
            Email = EmailFor(phone),
            PasswordHash = PasswordHash.Create(Password),
        });
        await context.SaveChangesAsync();
        return phone;
    }

    /// <summary>Signs an admin in through the real door, enrols the authenticator, and returns the client with its session.</summary>
    private static async Task<(HttpClient Client, string Secret)> SignInAsync(MoonlightApiFactory factory, string phone)
    {
        var client = factory.CreateClient();
        var start = await client.PostAsJsonAsync("/api/v1/console/session", new { email = EmailFor(phone), password = Password });
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var challengeToken = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeToken").GetString()!;

        var enrol = await client.PostAsJsonAsync("/api/v1/console/session/totp/enrol", new { challengeToken });
        Assert.Equal(HttpStatusCode.OK, enrol.StatusCode);

        using var scope = factory.Services.CreateScope();
        var protector = factory.Services.GetRequiredService<ConsoleSecretProtector>();
        var context = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
        var user = await context.Users.AsNoTracking().FirstAsync(u => u.Phone == phone);
        Assert.True(protector.TryUnprotect(user.TotpSecret!, out var secret));

        var verify = await client.PostAsJsonAsync("/api/v1/console/session/totp", new
        {
            challengeToken,
            code = Totp.Code(Totp.Base32Decode(secret), factory.Clock.GetUtcNow()),
        });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        var token = (await verify.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (client, secret);
    }

    private static string CodeAt(MoonlightApiFactory factory, string secret) =>
        Totp.Code(Totp.Base32Decode(secret), factory.Clock.GetUtcNow());

    private static async Task<string> ChallengeAsync(HttpClient client, string phone)
    {
        var start = await client.PostAsJsonAsync("/api/v1/console/session", new { email = EmailFor(phone), password = Password });
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        return (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeToken").GetString()!;
    }

    // The list is the console's own accounts: it names the caller, counts the recovery codes still unused, and carries
    // nothing that could be used to sign in as anyone.
    [Fact]
    public async Task The_admin_list_names_the_caller_and_never_a_hash_or_a_secret()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var phone = NewPhone();
        await AddAdminAsync(factory, phone);
        var (client, _) = await SignInAsync(factory, phone);

        var response = await client.GetAsync("/api/v1/console/admins");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("totpsecret", raw.ToLowerInvariant());
        Assert.DoesNotContain("passwordhash", raw.ToLowerInvariant());

        var body = JsonDocument.Parse(raw).RootElement;
        var me = body.GetProperty("admins").EnumerateArray()
            .Single(a => a.GetProperty("email").GetString() == EmailFor(phone));
        Assert.Equal(body.GetProperty("currentAdminId").GetGuid(), me.GetProperty("id").GetGuid());
        Assert.Equal(phone, me.GetProperty("phone").GetString());
        Assert.True(me.GetProperty("isActive").GetBoolean());
        Assert.Equal(10, me.GetProperty("recoveryCodesLeft").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, me.GetProperty("authenticatorEnabledAt").ValueKind);
    }

    // A console account is only as good as its password: the twelve characters the sign-in enforces apply to the account
    // being created too, and the refusal names the field.
    [Fact]
    public async Task A_new_admin_needs_a_twelve_character_password_and_a_free_email()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var phone = NewPhone();
        await AddAdminAsync(factory, phone);
        var (client, _) = await SignInAsync(factory, phone);

        var secondPhone = NewPhone();
        var weak = await client.PostAsJsonAsync("/api/v1/console/admins", new
        {
            email = EmailFor(secondPhone),
            phone = secondPhone,
            fullName = "Second admin",
            password = "elevenchars",
        });
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        var problem = await weak.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("VALIDATION_FAILED", problem.GetProperty("code").GetString());
        Assert.True(problem.GetProperty("errors").TryGetProperty("password", out _));

        var created = await client.PostAsJsonAsync("/api/v1/console/admins", new
        {
            email = EmailFor(secondPhone),
            phone = secondPhone,
            fullName = "Second admin",
            password = "a-second-console-password",
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var admin = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(EmailFor(secondPhone), admin.GetProperty("email").GetString());
        Assert.Equal(0, admin.GetProperty("recoveryCodesLeft").GetInt32());
        Assert.Equal(JsonValueKind.Null, admin.GetProperty("authenticatorEnabledAt").ValueKind);

        // The same address again is the same person: one account, not two.
        var duplicate = await client.PostAsJsonAsync("/api/v1/console/admins", new
        {
            email = EmailFor(secondPhone),
            phone = NewPhone(),
            fullName = "Second admin",
            password = "a-second-console-password",
        });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal("EMAIL_TAKEN", (await duplicate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    // You cannot shut your own door, and deactivating someone else shuts theirs immediately: the session they were
    // holding stops answering, and so does the sign-in page.
    [Fact]
    public async Task Deactivating_an_admin_ends_their_session_and_never_your_own()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var mine = NewPhone();
        var theirs = NewPhone();
        await AddAdminAsync(factory, mine);
        await AddAdminAsync(factory, theirs);
        var (client, _) = await SignInAsync(factory, mine);
        var (theirClient, _) = await SignInAsync(factory, theirs);

        var list = await client.GetAsync("/api/v1/console/admins");
        var body = await list.Content.ReadFromJsonAsync<JsonElement>();
        var meId = body.GetProperty("currentAdminId").GetGuid();
        var theirId = body.GetProperty("admins").EnumerateArray()
            .Single(a => a.GetProperty("email").GetString() == EmailFor(theirs)).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await theirClient.GetAsync("/api/v1/console/admins")).StatusCode);

        var self = await client.PostAsync($"/api/v1/console/admins/{meId}/deactivate", null);
        Assert.Equal(HttpStatusCode.Conflict, self.StatusCode);
        Assert.Equal("LAST_ADMIN", (await self.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        var off = await client.PostAsync($"/api/v1/console/admins/{theirId}/deactivate", null);
        Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        Assert.False((await off.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("isActive").GetBoolean());

        Assert.Equal(HttpStatusCode.Unauthorized, (await theirClient.GetAsync("/api/v1/console/admins")).StatusCode);

        using var signedOut = factory.CreateClient();
        var refused = await signedOut.PostAsJsonAsync("/api/v1/console/session", new { email = EmailFor(theirs), password = Password });
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

        // And back on again, so the switch is not one-way.
        var on = await client.PostAsync($"/api/v1/console/admins/{theirId}/activate", null);
        Assert.Equal(HttpStatusCode.OK, on.StatusCode);
        Assert.True((await on.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("isActive").GetBoolean());
    }

    // Recovery codes are the way back in when the phone is lost, so replacing them costs the password and a live code:
    // a stolen session alone cannot mint itself a new key.
    [Fact]
    public async Task Recovery_codes_are_replaced_only_with_the_password_and_a_live_code()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var phone = NewPhone();
        await AddAdminAsync(factory, phone);
        var (client, secret) = await SignInAsync(factory, phone);
        factory.Clock.Advance(TimeSpan.FromSeconds(31));

        var wrongPassword = await client.PostAsJsonAsync("/api/v1/console/security/recovery-codes", new
        {
            currentPassword = "not-the-current-password",
            totpCode = CodeAt(factory, secret),
        });
        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);

        var wrongCode = await client.PostAsJsonAsync("/api/v1/console/security/recovery-codes", new
        {
            currentPassword = Password,
            totpCode = "000000",
        });
        Assert.Equal(HttpStatusCode.BadRequest, wrongCode.StatusCode);
        Assert.Equal("OTP_INVALID", (await wrongCode.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        var replaced = await client.PostAsJsonAsync("/api/v1/console/security/recovery-codes", new
        {
            currentPassword = Password,
            totpCode = CodeAt(factory, secret),
        });
        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        var codes = (await replaced.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("recoveryCodes");
        Assert.Equal(10, codes.GetArrayLength());

        // One of the new codes opens the console, and only once.
        using var signedOut = factory.CreateClient();
        var fresh = codes[0].GetString()!;
        var withCode = await signedOut.PostAsJsonAsync("/api/v1/console/session/totp", new
        {
            challengeToken = await ChallengeAsync(signedOut, phone),
            recoveryCode = fresh,
        });
        Assert.Equal(HttpStatusCode.OK, withCode.StatusCode);

        var again = await signedOut.PostAsJsonAsync("/api/v1/console/session/totp", new
        {
            challengeToken = await ChallengeAsync(signedOut, phone),
            recoveryCode = fresh,
        });
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
    }

    // Switching the authenticator off takes the same two factors, ends the session that asked for it, and leaves the
    // next sign-in at the enrolment step with a new QR and a new set of recovery codes.
    [Fact]
    public async Task Resetting_the_authenticator_ends_the_session_and_enrols_again_at_the_next_sign_in()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var phone = NewPhone();
        await AddAdminAsync(factory, phone);
        var (client, secret) = await SignInAsync(factory, phone);
        factory.Clock.Advance(TimeSpan.FromSeconds(31));

        var reset = await client.PostAsJsonAsync("/api/v1/console/security/authenticator/reset", new
        {
            currentPassword = Password,
            totpCode = CodeAt(factory, secret),
        });
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);

        // The session this was called from needed an enrolled authenticator, and there is none now.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/console/security")).StatusCode);

        using var signedOut = factory.CreateClient();
        var start = await signedOut.PostAsJsonAsync("/api/v1/console/session", new { email = EmailFor(phone), password = Password });
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        Assert.Equal("enrol", (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("nextStep").GetString());
    }

    // Every one of these changes is a change to who can open the console, so each leaves a row in the console's own
    // audit trail, written by the account that made it.
    [Fact]
    public async Task Every_change_writes_its_audit_row()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var phone = NewPhone();
        await AddAdminAsync(factory, phone);
        var (client, secret) = await SignInAsync(factory, phone);
        var actor = EmailFor(phone);

        var secondPhone = NewPhone();
        var created = await client.PostAsJsonAsync("/api/v1/console/admins", new
        {
            email = EmailFor(secondPhone),
            phone = secondPhone,
            fullName = "Second admin",
            password = "a-second-console-password",
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var secondId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/v1/console/admins/{secondId}/deactivate", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/v1/console/admins/{secondId}/activate", null)).StatusCode);

        factory.Clock.Advance(TimeSpan.FromSeconds(31));
        var replaced = await client.PostAsJsonAsync("/api/v1/console/security/recovery-codes", new
        {
            currentPassword = Password,
            totpCode = CodeAt(factory, secret),
        });
        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);

        var audit = await client.GetAsync("/api/v1/console/audit?pageSize=100");
        Assert.Equal(HttpStatusCode.OK, audit.StatusCode);
        var rows = (await audit.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").EnumerateArray()
            .Where(r => r.GetProperty("actor").GetString() == actor)
            .Select(r => r.GetProperty("action").GetString())
            .ToList();
        Assert.Contains("admin.created", rows);
        Assert.Contains("admin.deactivated", rows);
        Assert.Contains("admin.activated", rows);
        Assert.Contains("admin.recovery-codes.regenerated", rows);

        // The reset ends this session, so its row is read straight from the table it was written to.
        factory.Clock.Advance(TimeSpan.FromSeconds(31));
        var reset = await client.PostAsJsonAsync("/api/v1/console/security/authenticator/reset", new
        {
            currentPassword = Password,
            totpCode = CodeAt(factory, secret),
        });
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);

        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
        var resets = await context.ConsoleAuditEntries.AsNoTracking()
            .Where(e => e.Action == "admin.authenticator.reset" && e.Actor == actor)
            .CountAsync();
        Assert.Equal(1, resets);
    }

    // The console can never be left with no way in: once the other admin is switched off, the one that is left cannot
    // switch itself off either. (The last-active clause in the service also covers a future route that deactivates
    // someone else on behalf of an account that is already inactive, which a console session cannot be.)
    [Fact]
    public async Task The_last_active_admin_cannot_be_switched_off()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var mine = NewPhone();
        var theirs = NewPhone();
        await AddAdminAsync(factory, mine);
        await AddAdminAsync(factory, theirs);
        var (client, _) = await SignInAsync(factory, mine);

        var body = await (await client.GetAsync("/api/v1/console/admins")).Content.ReadFromJsonAsync<JsonElement>();
        var meId = body.GetProperty("currentAdminId").GetGuid();
        var theirId = body.GetProperty("admins").EnumerateArray()
            .Single(a => a.GetProperty("email").GetString() == EmailFor(theirs)).GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/v1/console/admins/{theirId}/deactivate", null)).StatusCode);

        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
        var active = await context.Users.AsNoTracking()
            .CountAsync(u => u.Role == UserRole.PlatformAdmin && u.IsActive && (u.Id == meId || u.Id == theirId));
        Assert.Equal(1, active);

        var self = await client.PostAsync($"/api/v1/console/admins/{meId}/deactivate", null);
        Assert.Equal(HttpStatusCode.Conflict, self.StatusCode);
        Assert.Equal("LAST_ADMIN", (await self.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task The_security_settings_are_the_callers_own()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var phone = NewPhone();
        await AddAdminAsync(factory, phone);
        var (client, _) = await SignInAsync(factory, phone);

        var response = await client.GetAsync("/api/v1/console/security");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(EmailFor(phone), body.GetProperty("email").GetString());
        Assert.Equal(phone, body.GetProperty("phone").GetString());
        Assert.Equal(10, body.GetProperty("recoveryCodesLeft").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, body.GetProperty("authenticatorEnabledAt").ValueKind);
    }

    [Fact]
    public async Task Both_routes_need_a_console_session()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/console/admins")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/console/security")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/console/admins", new { })).StatusCode);
    }
}
