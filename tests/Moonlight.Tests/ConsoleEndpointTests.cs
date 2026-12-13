using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using Moonlight.Api.Common;
using Moonlight.Api.Console.Auth;
using Moonlight.Api.Console.Features.Catalog;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Tests;

// The console routes sit on the clinic's real tables, are served only where they have their own keys, and never answer
// without a console session. The platform admin's only door is here: the phone code, then the authenticator.
public class ConsoleEndpointTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    private static Dictionary<string, string?> WithKeys() => new()
    {
        ["Console:Jwt:Key"] = "console-test-key-console-test-key-32",
        ["Console:SecretKey"] = "console-test-secret-key-console-test-32",
    };

    private static string LastCode(MoonlightApiFactory factory, string phone)
    {
        var message = factory.Sms.Sent.LastOrDefault(s => s.Phone == phone).Message;
        var match = Regex.Match(message ?? "", @"\d{6}");
        return match.Success ? match.Value : throw new InvalidOperationException("No code was recorded for " + phone);
    }

    private static string NewPhone() => "+2010000" + Random.Shared.Next(10000, 99999);

    private const string Password = "console-test-password";

    private static string EmailFor(string phone) => phone.TrimStart('+') + "@console.test";

    private static async Task<string> CreateAdminAsync(MoonlightApiFactory factory, string phone)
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

    private static async Task<(string ChallengeToken, string Secret)> StartSignInAsync(HttpClient client, MoonlightApiFactory factory, string phone)
    {
        var challenge = await client.PostAsJsonAsync("/api/v1/console/session", new { email = EmailFor(phone), password = Password });
        Assert.Equal(HttpStatusCode.OK, challenge.StatusCode);
        var body = await challenge.Content.ReadFromJsonAsync<JsonElement>();
        var challengeToken = body.GetProperty("challengeToken").GetString()!;

        var enrol = await client.PostAsJsonAsync("/api/v1/console/session/totp/enrol", new { challengeToken });
        Assert.Equal(HttpStatusCode.OK, enrol.StatusCode);
        var enrolment = await enrol.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(10, enrolment.GetProperty("recoveryCodes").GetArrayLength());

        var protector = factory.Services.GetRequiredService<ConsoleSecretProtector>();
        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
        var user = await context.Users.AsNoTracking().FirstAsync(u => u.Phone == phone);
        Assert.True(protector.TryUnprotect(user.TotpSecret!, out var secret));
        return (challengeToken, secret);
    }

    private static string CodeFor(string secret) => Totp.Code(Totp.Base32Decode(secret), DateTimeOffset.UtcNow);

    /// <summary>A code for the factory's own clock, so advancing the clock moves the code with it.</summary>
    private static string CodeAt(MoonlightApiFactory factory, string secret) =>
        Totp.Code(Totp.Base32Decode(secret), factory.Clock.GetUtcNow());

    [Fact]
    public void The_catalog_covers_every_feature_key()
    {
        var catalog = FeatureCatalog.All.Select(f => f.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray();

        Assert.Equal(FeatureKeys.All.OrderBy(k => k, StringComparer.Ordinal).ToArray(), catalog);
    }

    [Fact]
    public async Task A_console_route_needs_a_console_session()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/v1/console/audit");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Without_a_key_the_console_routes_are_not_served()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: new()
        {
            ["Console:Jwt:Key"] = "",
            ["Console:SecretKey"] = "",
        });
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/v1/console/audit");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // The key that serves the routes has to be the key that signs and validates the sessions: one setting, not two.
    [Fact]
    public async Task The_documented_key_configures_the_console_it_serves()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        var options = factory.Services.GetRequiredService<IOptions<ConsoleOptions>>().Value;

        Assert.True(options.IsConfigured);
        Assert.Equal("console-test-key-console-test-key-32", options.JwtKey);
    }

    [Fact]
    public async Task The_flat_key_setting_is_still_accepted()
    {
        await using var factory = new MoonlightApiFactory(
            db.ConnectionString,
            settings: new() { ["Console:JwtKey"] = "console-test-key-console-test-key-32", ["Console:SecretKey"] = "console-test-secret-key-console-test-32" });
        var options = factory.Services.GetRequiredService<IOptions<ConsoleOptions>>().Value;

        Assert.True(options.IsConfigured);
    }

    // Both keys, or nothing: the session key alone would leave the authenticator secrets encrypted with nothing.
    [Fact]
    public async Task Without_a_secret_key_the_console_is_not_served()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: new()
        {
            ["Console:Jwt:Key"] = "console-test-key-console-test-key-32",
            ["Console:SecretKey"] = "",
        });
        var options = factory.Services.GetRequiredService<IOptions<ConsoleOptions>>().Value;
        using var client = factory.CreateClient();

        Assert.False(options.IsConfigured);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/console/audit")).StatusCode);
    }

    // The whole way in: the phone code, enrolment, the first authenticator code, and the console answering.
    [Fact]
    public async Task A_platform_admin_enrols_then_reaches_the_console()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var phone = await CreateAdminAsync(factory, NewPhone());
        using var client = factory.CreateClient();

        var (challengeToken, secret) = await StartSignInAsync(client, factory, phone);

        var verify = await client.PostAsJsonAsync("/api/v1/console/session/totp", new { challengeToken, code = CodeFor(secret) });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        var session = await verify.Content.ReadFromJsonAsync<JsonElement>();
        var token = session.GetProperty("token").GetString()!;

        using (var scope = factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
            var user = await context.Users.AsNoTracking().FirstAsync(u => u.Phone == phone);
            Assert.NotNull(user.TotpEnabledAt);
            Assert.NotNull(user.TotpLastStep);
        }

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/console/clinics")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/admin/clinics")).StatusCode);
    }

    // QA C-02: the New clinic form promised "one of the platform's cities" and offered a free-text field, so a city was
    // only refused after submit and a town typed two ways split the patient search. The console needs the list it must
    // choose from, and every city on it has to be one the create endpoint accepts.
    [Fact]
    public async Task The_console_offers_the_cities_and_governorates_a_clinic_may_have()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        var phone = await CreateAdminAsync(factory, NewPhone());
        using var client = factory.CreateClient();
        var (challengeToken, secret) = await StartSignInAsync(client, factory, phone);
        var verify = await client.PostAsJsonAsync("/api/v1/console/session/totp", new { challengeToken, code = CodeFor(secret) });
        var session = await verify.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.GetProperty("token").GetString());

        var reference = await client.GetFromJsonAsync<JsonElement>("/api/v1/console/clinics/reference");
        var cities = reference.GetProperty("cities").EnumerateArray().ToList();
        var regions = reference.GetProperty("regions").EnumerateArray().Select(r => r.GetString()).ToList();

        Assert.Contains(cities, c => c.GetProperty("name").GetString() == "Cairo" && c.GetProperty("region").GetString() == "Cairo");
        // Mansoura sits in Dakahlia: the console shows the governorate it will get, not the town's own name.
        Assert.Contains(cities, c => c.GetProperty("name").GetString() == "Mansoura" && c.GetProperty("region").GetString() == "Dakahlia");
        Assert.Contains("Dakahlia", regions);

        // Every city the console can offer is a city the create endpoint accepts, with the governorate derived.
        foreach (var city in cities.Select(c => c.GetProperty("name").GetString()!).Take(4))
        {
            var created = await client.PostAsJsonAsync("/api/v1/console/clinics", new
            {
                nameAr = "عيادة",
                nameEn = "Clinic " + city,
                addressAr = "شارع",
                addressEn = "Street",
                city,
                phone = "0221234567",
            });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var body = await created.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(city, body.GetProperty("city").GetString());
            Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("region").GetString()));
        }
    }

    // QA C-17 and C-18: the clinic page found its own row by reading the first hundred clinics, so a clinic past that
    // point opened under a generic title, and an id that does not exist drew an empty page instead of saying so.
    [Fact]
    public async Task The_console_reads_one_clinic_by_its_id_and_says_so_when_it_is_missing()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        var phone = await CreateAdminAsync(factory, NewPhone());
        using var client = factory.CreateClient();
        var (challengeToken, secret) = await StartSignInAsync(client, factory, phone);
        var verify = await client.PostAsJsonAsync("/api/v1/console/session/totp", new { challengeToken, code = CodeFor(secret) });
        var session = await verify.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.GetProperty("token").GetString());

        var created = await client.PostAsJsonAsync("/api/v1/console/clinics", new
        {
            nameAr = "عيادة",
            nameEn = "Clinic by id",
            addressAr = "شارع",
            addressEn = "Street",
            city = "Cairo",
            phone = "0221234567",
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();

        var one = await client.GetAsync($"/api/v1/console/clinics/{id}");
        Assert.Equal(HttpStatusCode.OK, one.StatusCode);
        var body = await one.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Clinic by id", body.GetProperty("nameEn").GetString());
        Assert.Equal("Cairo", body.GetProperty("city").GetString());

        // An id that is not a clinic is a 404 the console can show, not an empty page.
        var missing = await client.GetAsync($"/api/v1/console/clinics/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    // QA C-07: a slug the supervisor typed that another clinic already had was silently changed to smile-care-clinic-2,
    // so the short link they believed they had belonged to a different clinic. A typed slug that is taken is now
    // refused with the field named; a slug derived from the name still gets a suffix, because nobody chose it.
    [Fact]
    public async Task A_slug_another_clinic_already_has_is_refused_instead_of_changed()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        var phone = await CreateAdminAsync(factory, NewPhone());
        using var client = factory.CreateClient();
        var (challengeToken, secret) = await StartSignInAsync(client, factory, phone);
        var verify = await client.PostAsJsonAsync("/api/v1/console/session/totp", new { challengeToken, code = CodeFor(secret) });
        var session = await verify.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.GetProperty("token").GetString());

        var first = await client.PostAsJsonAsync("/api/v1/console/clinics", new
        {
            nameAr = "عيادة سمايل",
            nameEn = "Smile care clinic",
            addressAr = "شارع",
            addressEn = "Street",
            city = "Cairo",
            phone = "0221234567",
            slug = "smile-care-clinic",
        });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal("smile-care-clinic", (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("slug").GetString());

        var second = await client.PostAsJsonAsync("/api/v1/console/clinics", new
        {
            nameAr = "عيادة سمايل الثانية",
            nameEn = "Smile care clinic second",
            addressAr = "شارع",
            addressEn = "Street",
            city = "Cairo",
            phone = "0221234568",
            slug = "smile-care-clinic",
        });
        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        var error = await second.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("VALIDATION_FAILED", error.GetProperty("code").GetString());
        Assert.True(error.GetProperty("errors").TryGetProperty("slug", out var slugErrors));
        // The message the console shows under the field reads as a sentence, capital letter and all.
        Assert.StartsWith("Slug is already used by another clinic.", slugErrors[0].GetString());

        // Nothing was published under the suffixed slug the supervisor never asked for.
        var list = await client.GetFromJsonAsync<JsonElement>("/api/v1/console/clinics");
        Assert.DoesNotContain(list.GetProperty("items").EnumerateArray(), c => c.GetProperty("slug").GetString() == "smile-care-clinic-2");

        // A slug derived from the name is still made unique without asking, because the supervisor did not pick it.
        var third = await client.PostAsJsonAsync("/api/v1/console/clinics", new
        {
            nameAr = "عيادة سمايل الثالثة",
            nameEn = "Smile care clinic",
            addressAr = "شارع",
            addressEn = "Street",
            city = "Cairo",
            phone = "0221234569",
        });
        Assert.Equal(HttpStatusCode.Created, third.StatusCode);
        Assert.Equal("smile-care-clinic-2", (await third.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("slug").GetString());
    }

    // QA C-20: the console listed every clinic with no way to search or to filter by state, so with more than a
    // screenful managing them meant scrolling.
    [Fact]
    public async Task The_console_searches_and_filters_the_clinic_list()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        var phone = await CreateAdminAsync(factory, NewPhone());
        using var client = factory.CreateClient();
        var (challengeToken, secret) = await StartSignInAsync(client, factory, phone);
        var verify = await client.PostAsJsonAsync("/api/v1/console/session/totp", new { challengeToken, code = CodeFor(secret) });
        var session = await verify.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.GetProperty("token").GetString());

        // The database is shared with the other cases in this class, so the term is unique to this one.
        var token = Guid.NewGuid().ToString("N")[..8];

        async Task<string> Create(string nameEn, string city)
        {
            var created = await client.PostAsJsonAsync("/api/v1/console/clinics", new
            {
                nameAr = "عيادة",
                nameEn,
                addressAr = "شارع",
                addressEn = "Street",
                city,
                phone = "0221234567",
            });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        }

        var smile = await Create($"Smile Care {token}", "Cairo");
        var other = await Create($"Night Dental {token}", "Mansoura");
        await client.PostAsync($"/api/v1/console/clinics/{other}/suspend", null);

        // The term matches the name; the total follows the filter rather than the whole platform.
        var byName = await client.GetFromJsonAsync<JsonElement>($"/api/v1/console/clinics?q={token}");
        Assert.Equal(2, byName.GetProperty("totalCount").GetInt32());
        Assert.Equal(2, byName.GetProperty("items").GetArrayLength());

        // The city is searchable too, whatever the case.
        var byCity = await client.GetFromJsonAsync<JsonElement>("/api/v1/console/clinics?q=MANSOurA");
        Assert.Contains(byCity.GetProperty("items").EnumerateArray(), c => c.GetProperty("id").GetString() == other);

        // The state filter answers only the clinics in that state.
        var active = await client.GetFromJsonAsync<JsonElement>($"/api/v1/console/clinics?q={token}&isActive=true");
        Assert.Equal(new[] { smile }, active.GetProperty("items").EnumerateArray().Select(c => c.GetProperty("id").GetString()).ToArray());
        var suspended = await client.GetFromJsonAsync<JsonElement>($"/api/v1/console/clinics?q={token}&isActive=false");
        Assert.Equal(new[] { other }, suspended.GetProperty("items").EnumerateArray().Select(c => c.GetProperty("id").GetString()).ToArray());
    }

    // The same authenticator code inside its own thirty seconds is a replay, not a second sign-in.
    [Fact]
    public async Task The_same_authenticator_code_cannot_sign_in_twice()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var phone = await CreateAdminAsync(factory, NewPhone());
        using var client = factory.CreateClient();

        var (challengeToken, secret) = await StartSignInAsync(client, factory, phone);
        var code = CodeFor(secret);

        var first = await client.PostAsJsonAsync("/api/v1/console/session/totp", new { challengeToken, code });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        var challenge = await client.PostAsJsonAsync("/api/v1/console/session", new { email = EmailFor(phone), password = Password });
        var again = await challenge.Content.ReadFromJsonAsync<JsonElement>();
        var secondChallenge = again.GetProperty("challengeToken").GetString()!;

        var replay = await client.PostAsJsonAsync("/api/v1/console/session/totp", new { challengeToken = secondChallenge, code });
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        var problem = await replay.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("OTP_INVALID", problem.GetProperty("code").GetString());
    }

    // A second look at the QR inside one sign-in attempt (a reload, a back button) must not mint a new secret behind the
    // one that was already scanned, or the authenticator is permanently out of step with the account.
    [Fact]
    public async Task Enrolling_twice_within_one_challenge_keeps_the_pending_secret()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var phone = await CreateAdminAsync(factory, NewPhone());
        using var client = factory.CreateClient();

        var start = await client.PostAsJsonAsync("/api/v1/console/session", new { email = EmailFor(phone), password = Password });
        var challengeToken = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeToken").GetString()!;

        var firstEnrol = await client.PostAsJsonAsync("/api/v1/console/session/totp/enrol", new { challengeToken });
        Assert.Equal(HttpStatusCode.OK, firstEnrol.StatusCode);
        var firstBody = await firstEnrol.Content.ReadFromJsonAsync<JsonElement>();

        var secondEnrol = await client.PostAsJsonAsync("/api/v1/console/session/totp/enrol", new { challengeToken });
        Assert.Equal(HttpStatusCode.OK, secondEnrol.StatusCode);
        var secondBody = await secondEnrol.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(firstBody.GetProperty("qrPngBase64").GetString(), secondBody.GetProperty("qrPngBase64").GetString());
        Assert.Equal(0, secondBody.GetProperty("recoveryCodes").GetArrayLength());

        // The secret behind the QR that was scanned the first time is still the one that verifies.
        using var scope = factory.Services.CreateScope();
        var protector = factory.Services.GetRequiredService<ConsoleSecretProtector>();
        var context = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
        var user = await context.Users.AsNoTracking().FirstAsync(u => u.Phone == phone);
        Assert.True(protector.TryUnprotect(user.TotpSecret!, out var secret));

        var verify = await client.PostAsJsonAsync("/api/v1/console/session/totp", new { challengeToken, code = CodeAt(factory, secret) });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
    }

    // A new sign-in attempt starts clean: a fresh secret and ten fresh recovery codes, and the secret handed out by the
    // previous attempt stops working. Two people who both know the password can never each scan a QR and both keep a
    // working secret without anyone noticing.
    [Fact]
    public async Task A_new_challenge_mints_a_new_secret_and_fresh_recovery_codes()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var phone = await CreateAdminAsync(factory, NewPhone());
        using var client = factory.CreateClient();

        var (firstChallenge, firstSecret) = await StartSignInAsync(client, factory, phone);

        var again = await client.PostAsJsonAsync("/api/v1/console/session", new { email = EmailFor(phone), password = Password });
        var secondChallenge = (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeToken").GetString()!;
        var secondEnrol = await client.PostAsJsonAsync("/api/v1/console/session/totp/enrol", new { challengeToken = secondChallenge });
        Assert.Equal(HttpStatusCode.OK, secondEnrol.StatusCode);
        var secondBody = await secondEnrol.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(10, secondBody.GetProperty("recoveryCodes").GetArrayLength());

        using var scope = factory.Services.CreateScope();
        var protector = factory.Services.GetRequiredService<ConsoleSecretProtector>();
        var context = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
        var user = await context.Users.AsNoTracking().FirstAsync(u => u.Phone == phone);
        Assert.True(protector.TryUnprotect(user.TotpSecret!, out var secondSecret));
        Assert.NotEqual(firstSecret, secondSecret);

        // The code from the first attempt's QR is refused now.
        var stale = await client.PostAsJsonAsync("/api/v1/console/session/totp", new { challengeToken = secondChallenge, code = CodeAt(factory, firstSecret) });
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        Assert.Equal("OTP_INVALID", (await stale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        // And the current one signs in.
        var verify = await client.PostAsJsonAsync("/api/v1/console/session/totp", new { challengeToken = secondChallenge, code = CodeAt(factory, secondSecret) });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
    }

    // Installing the app, scanning the QR and typing the first code takes minutes, so the enrolment step gets its own
    // longer window than a plain code entry.
    [Fact]
    public async Task The_enrolment_step_outlives_the_short_code_window()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var phone = await CreateAdminAsync(factory, NewPhone());
        using var client = factory.CreateClient();

        var start = await client.PostAsJsonAsync("/api/v1/console/session", new { email = EmailFor(phone), password = Password });
        var challengeToken = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeToken").GetString()!;

        factory.Clock.Advance(TimeSpan.FromMinutes(10));

        var enrol = await client.PostAsJsonAsync("/api/v1/console/session/totp/enrol", new { challengeToken });
        Assert.Equal(HttpStatusCode.OK, enrol.StatusCode);
    }

    // A dead challenge says so, instead of borrowing the wrong-password message on the code step.
    [Fact]
    public async Task An_expired_challenge_says_the_step_expired_not_the_password()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var phone = await CreateAdminAsync(factory, NewPhone());
        using var client = factory.CreateClient();

        var (challengeToken, _) = await StartSignInAsync(client, factory, phone);
        factory.Clock.Advance(TimeSpan.FromMinutes(31));

        var verify = await client.PostAsJsonAsync("/api/v1/console/session/totp", new { challengeToken, code = "123456" });
        Assert.Equal(HttpStatusCode.Unauthorized, verify.StatusCode);
        var problem = await verify.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("SESSION_EXPIRED", problem.GetProperty("code").GetString());
    }

    // The ordinary sign-in hands out no clinic token to a platform admin, whatever code it was given.
    [Fact]
    public async Task The_ordinary_sign_in_refuses_a_platform_admin()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var phone = await CreateAdminAsync(factory, NewPhone());
        using var client = factory.CreateClient();

        var requested = await client.PostAsJsonAsync("/api/v1/auth/otp/request", new { phone });
        Assert.Equal(HttpStatusCode.NoContent, requested.StatusCode);

        var withRealCode = await client.PostAsJsonAsync("/api/v1/auth/otp/verify", new { phone, code = LastCode(factory, phone) });
        Assert.Equal(HttpStatusCode.BadRequest, withRealCode.StatusCode);
        Assert.Equal("OTP_INVALID", (await withRealCode.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        var withFixedCode = await client.PostAsJsonAsync("/api/v1/auth/otp/verify", new { phone, code = MoonlightApiFactory.FixedOtp });
        Assert.Equal(HttpStatusCode.BadRequest, withFixedCode.StatusCode);
    }

    // And a clinic token, whoever it belongs to, does not open the platform admin surface.
    [Fact]
    public async Task A_clinic_token_does_not_open_the_admin_routes()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var phone = NewPhone();
        using (var scope = factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
            context.Users.Add(new User { Phone = phone, FullName = "Reception", Role = UserRole.ClinicStaff, CreatedAt = DateTime.UtcNow });
            await context.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        var requested = await client.PostAsJsonAsync("/api/v1/auth/otp/request", new { phone });
        Assert.Equal(HttpStatusCode.NoContent, requested.StatusCode);
        var signedIn = await client.PostAsJsonAsync("/api/v1/auth/otp/verify", new { phone, code = MoonlightApiFactory.FixedOtp });
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        var token = (await signedIn.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        // A clinic token is not a credential on the admin surface at all: it answers to the console scheme only.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/admin/clinics")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/console/clinics")).StatusCode);
    }
    // The first step is answered the same way for an unknown address and a wrong password, and five wrong passwords lock
    // the account for a while.
    [Fact]
    public async Task Wrong_passwords_lock_the_console_account()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var phone = await CreateAdminAsync(factory, NewPhone());
        using var client = factory.CreateClient();

        var unknown = await client.PostAsJsonAsync("/api/v1/console/session", new { email = "nobody@console.test", password = Password });
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var wrong = await client.PostAsJsonAsync("/api/v1/console/session", new { email = EmailFor(phone), password = "not-the-password" });
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        var locked = await client.PostAsJsonAsync("/api/v1/console/session", new { email = EmailFor(phone), password = Password });
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
    }

    // The authenticator is switched on by a code from the authenticator itself. A recovery code is for getting back in
    // afterwards, and cannot stand in for the first verify.
    [Fact]
    public async Task A_recovery_code_cannot_be_the_first_verify()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var phone = await CreateAdminAsync(factory, NewPhone());
        using var client = factory.CreateClient();

        var challenge = await client.PostAsJsonAsync("/api/v1/console/session", new { email = EmailFor(phone), password = Password });
        Assert.Equal(HttpStatusCode.OK, challenge.StatusCode);
        var challengeToken = (await challenge.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challengeToken").GetString()!;

        var enrol = await client.PostAsJsonAsync("/api/v1/console/session/totp/enrol", new { challengeToken });
        Assert.Equal(HttpStatusCode.OK, enrol.StatusCode);
        var enrolment = await enrol.Content.ReadFromJsonAsync<JsonElement>();
        var recoveryCode = enrolment.GetProperty("recoveryCodes")[0].GetString()!;

        var withRecovery = await client.PostAsJsonAsync("/api/v1/console/session/totp", new { challengeToken, recoveryCode });
        Assert.Equal(HttpStatusCode.BadRequest, withRecovery.StatusCode);
        Assert.Equal("OTP_INVALID", (await withRecovery.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        var protector = factory.Services.GetRequiredService<ConsoleSecretProtector>();
        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
        var user = await context.Users.AsNoTracking().FirstAsync(u => u.Phone == phone);
        Assert.Null(user.TotpEnabledAt);
        Assert.True(protector.TryUnprotect(user.TotpSecret!, out var secret));

        var withCode = await client.PostAsJsonAsync("/api/v1/console/session/totp", new { challengeToken, code = CodeFor(secret) });
        Assert.Equal(HttpStatusCode.OK, withCode.StatusCode);
    }

    // A key shorter than 32 characters is treated as no key: the console is not served under something that can be guessed.
    [Fact]
    public async Task A_short_key_leaves_the_console_unserved()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: new()
        {
            ["Console:Jwt:Key"] = "too-short-to-be-a-key",
            ["Console:SecretKey"] = "console-test-secret-key-console-test-32",
        });
        var options = factory.Services.GetRequiredService<IOptions<ConsoleOptions>>().Value;
        using var client = factory.CreateClient();

        Assert.False(options.IsConfigured);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/console/audit")).StatusCode);
    }

    // The console's password changes with what the account has now plus a code from its authenticator, never with one.
    [Fact]
    public async Task The_password_changes_with_the_current_one_and_a_code_from_the_authenticator()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        var phone = NewPhone();
        await CreateAdminAsync(factory, phone);
        using var client = factory.CreateClient();
        var (challengeToken, secret) = await StartSignInAsync(client, factory, phone);
        var signIn = await client.PostAsJsonAsync("/api/v1/console/session/totp", new { challengeToken, code = CodeAt(factory, secret) });
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        var token = (await signIn.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;

        // A later step: the code that signed in cannot be used a second time.
        factory.Clock.Advance(TimeSpan.FromSeconds(31));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        const string NewPassword = "a-new-console-password";
        var change = await client.PostAsJsonAsync("/api/v1/console/session/password", new
        {
            currentPassword = Password,
            totpCode = CodeAt(factory, secret),
            newPassword = NewPassword,
        });
        Assert.Equal(HttpStatusCode.NoContent, change.StatusCode);

        client.DefaultRequestHeaders.Authorization = null;
        var withOld = await client.PostAsJsonAsync("/api/v1/console/session", new { email = EmailFor(phone), password = Password });
        Assert.Equal(HttpStatusCode.Unauthorized, withOld.StatusCode);
        var withNew = await client.PostAsJsonAsync("/api/v1/console/session", new { email = EmailFor(phone), password = NewPassword });
        Assert.Equal(HttpStatusCode.OK, withNew.StatusCode);
    }

    [Fact]
    public async Task A_wrong_current_password_leaves_the_console_password_alone()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        var phone = NewPhone();
        await CreateAdminAsync(factory, phone);
        using var client = factory.CreateClient();
        var (challengeToken, secret) = await StartSignInAsync(client, factory, phone);
        var signIn = await client.PostAsJsonAsync("/api/v1/console/session/totp", new { challengeToken, code = CodeAt(factory, secret) });
        var token = (await signIn.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;

        factory.Clock.Advance(TimeSpan.FromSeconds(31));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var change = await client.PostAsJsonAsync("/api/v1/console/session/password", new
        {
            currentPassword = "not-the-current-password",
            totpCode = CodeAt(factory, secret),
            newPassword = "a-new-console-password",
        });
        Assert.Equal(HttpStatusCode.Unauthorized, change.StatusCode);

        client.DefaultRequestHeaders.Authorization = null;
        var stillOld = await client.PostAsJsonAsync("/api/v1/console/session", new { email = EmailFor(phone), password = Password });
        Assert.Equal(HttpStatusCode.OK, stillOld.StatusCode);
    }

    // Twelve characters is the floor: a console session reaches every clinic, so the shortest allowed password is not a
    // formality, and the refusal names the field instead of quietly accepting it.
    [Fact]
    public async Task A_new_password_shorter_than_twelve_characters_is_refused()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        var phone = NewPhone();
        await CreateAdminAsync(factory, phone);
        using var client = factory.CreateClient();
        var (challengeToken, secret) = await StartSignInAsync(client, factory, phone);
        var signIn = await client.PostAsJsonAsync("/api/v1/console/session/totp", new { challengeToken, code = CodeAt(factory, secret) });
        var token = (await signIn.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;

        factory.Clock.Advance(TimeSpan.FromSeconds(31));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var change = await client.PostAsJsonAsync("/api/v1/console/session/password", new
        {
            currentPassword = Password,
            totpCode = CodeAt(factory, secret),
            newPassword = "elevenchars",
        });
        Assert.Equal(HttpStatusCode.BadRequest, change.StatusCode);

        client.DefaultRequestHeaders.Authorization = null;
        var stillOld = await client.PostAsJsonAsync("/api/v1/console/session", new { email = EmailFor(phone), password = Password });
        Assert.Equal(HttpStatusCode.OK, stillOld.StatusCode);
    }

    [Fact]
    public async Task Changing_the_password_needs_a_console_session()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        using var client = factory.CreateClient();

        var change = await client.PostAsJsonAsync("/api/v1/console/session/password", new
        {
            currentPassword = Password,
            totpCode = "123456",
            newPassword = "a-new-console-password",
        });

        Assert.Equal(HttpStatusCode.Unauthorized, change.StatusCode);
    }
    private sealed record ConsoleSession(HttpClient Client, Guid ClinicId, string Email);

    /// <summary>A signed-in console session with no clinic of its own, and the email it signed in with.</summary>
    private static async Task<ConsoleSession> ConsoleAsync(MoonlightApiFactory factory, string? phone = null)
    {
        phone ??= await CreateAdminAsync(factory, NewPhone());
        var client = factory.CreateClient();
        var (challengeToken, secret) = await StartSignInAsync(client, factory, phone);
        var verify = await client.PostAsJsonAsync("/api/v1/console/session/totp", new { challengeToken, code = CodeAt(factory, secret) });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        var session = await verify.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.GetProperty("token").GetString()!);
        return new ConsoleSession(client, Guid.Empty, EmailFor(phone));
    }

    /// <summary>A signed-in console session, and one clinic created through it.</summary>
    private static async Task<ConsoleSession> ConsoleWithClinicAsync(MoonlightApiFactory factory)
    {
        var session = await ConsoleAsync(factory);
        var created = await session.Client.PostAsJsonAsync("/api/v1/console/clinics", new
        {
            nameAr = "عيادة الاختبار",
            nameEn = "Test Clinic",
            addressAr = "شارع الاختبار",
            addressEn = "Test street",
            city = "Cairo",
            phone = "+20221111111",
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var clinic = await created.Content.ReadFromJsonAsync<JsonElement>();
        return session with { ClinicId = clinic.GetProperty("id").GetGuid() };
    }

    /// <summary>Adds one person to a clinic through the admin surface the console uses, and returns their user id.</summary>
    private static async Task<Guid> AddStaffAsync(HttpClient client, Guid clinicId, string phone, bool isAdmin = false)
    {
        var added = await client.PostAsJsonAsync($"/api/v1/admin/clinics/{clinicId}/users", new
        {
            phone,
            fullName = "Nour Adel",
            role = "ClinicStaff",
            isAdmin,
        });
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        return (await added.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement[]> AuditOfAsync(HttpClient client, Guid clinicId)
    {
        var audit = await client.GetFromJsonAsync<JsonElement>($"/api/v1/console/audit?clinicId={clinicId}&pageSize=100");
        return audit.GetProperty("items").EnumerateArray().ToArray();
    }

    /// <summary>The console's whole audit trail, newest first, whatever clinic the rows belong to.</summary>
    private static async Task<JsonElement[]> AllRowsAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>("/api/v1/console/audit?pageSize=100"))
            .GetProperty("items").EnumerateArray().ToArray();

    private static async Task<JsonElement[]> RowsOfAsync(HttpClient client, Guid? clinicId, string action)
    {
        var rows = clinicId is { } id ? await AuditOfAsync(client, id) : await AllRowsAsync(client);
        return rows.Where(r => r.GetProperty("action").GetString() == action).ToArray();
    }

    /// <summary>
    /// Rows for one action, written by one actor. The test database is shared between tests, so a platform-level row
    /// another test wrote is not this test's to count: scope to the admin this test signed in as.
    /// </summary>
    private static async Task<JsonElement[]> RowsOfActorAsync(HttpClient client, string action, string actor) =>
        (await AllRowsAsync(client))
            .Where(r => r.GetProperty("action").GetString() == action && r.GetProperty("actor").GetString() == actor)
            .ToArray();

    /// <summary>
    /// A console row answers five things: who did it, when, on which clinic, and what changed from what to what. Every
    /// action the console takes is checked against the same shape here.
    /// </summary>
    private static JsonElement AssertRow(JsonElement row, string action, string actor, Guid? clinicId, MoonlightApiFactory factory)
    {
        Assert.Equal(action, row.GetProperty("action").GetString());
        Assert.Equal(actor, row.GetProperty("actor").GetString());
        if (clinicId is { } id)
        {
            Assert.Equal(id, row.GetProperty("clinicId").GetGuid());
        }
        else
        {
            Assert.Equal(JsonValueKind.Null, row.GetProperty("clinicId").ValueKind);
        }

        var at = row.GetProperty("at").GetDateTime();
        Assert.True(
            Math.Abs((at - factory.Clock.GetUtcNow().UtcDateTime).TotalSeconds) < 5,
            $"the row is stamped {at:o}, the change happened at {factory.Clock.GetUtcNow().UtcDateTime:o}");
        return row.GetProperty("details");
    }

    private static Task<HttpResponseMessage> SetFeatureAsync(HttpClient client, Guid clinicId, string key, bool? value) =>
        client.PutAsJsonAsync($"/api/v1/console/clinics/{clinicId}/features", new { features = new Dictionary<string, bool?> { [key] = value } });

    // The console offers a switch for every key, but seven of them answer for the whole deployment. The payload says
    // which, so the page can show those read-only instead of a switch the API refuses.
    [Fact]
    public async Task The_features_payload_marks_the_platform_keys_and_no_others()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        var console = await ConsoleWithClinicAsync(factory);
        using var client = console.Client;

        var payload = await client.GetFromJsonAsync<JsonElement>($"/api/v1/console/clinics/{console.ClinicId}/features");
        var features = payload.GetProperty("features");

        var marked = features.EnumerateObject()
            .Where(f => f.Value.GetProperty("platform").GetBoolean())
            .Select(f => f.Name)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(FeatureKeys.Platform.OrderBy(k => k, StringComparer.Ordinal).ToArray(), marked);
        // A clinic's own switch is still answered as one, and the whole catalog is there.
        Assert.False(features.GetProperty(FeatureKeys.TeamManagement).GetProperty("platform").GetBoolean());
        Assert.True(features.TryGetProperty(FeatureKeys.TeamManagement, out _));
    }

    // Every change of a switch is written down with the key and both values, and only a real change is.
    [Fact]
    public async Task A_key_change_is_written_down_with_the_key_and_both_values()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        var console = await ConsoleWithClinicAsync(factory);
        using var client = console.Client;
        var clinicId = console.ClinicId;

        Assert.Empty(await RowsOfAsync(client, clinicId, "feature.changed"));

        Assert.Equal(HttpStatusCode.OK, (await SetFeatureAsync(client, clinicId, FeatureKeys.TeamManagement, true)).StatusCode);

        // Who, when, which clinic, which key, and what changed to what: all five on the row.
        var entry = Assert.Single(await RowsOfAsync(client, clinicId, "feature.changed"));
        var details = AssertRow(entry, "feature.changed", console.Email, clinicId, factory);
        Assert.Equal(FeatureKeys.TeamManagement, details.GetProperty("key").GetString());
        Assert.Equal(JsonValueKind.Null, details.GetProperty("from").ValueKind);
        Assert.True(details.GetProperty("to").GetBoolean());

        // Asking for the value it already has changes nothing, so nothing is written.
        Assert.Equal(HttpStatusCode.OK, (await SetFeatureAsync(client, clinicId, FeatureKeys.TeamManagement, true)).StatusCode);
        Assert.Single(await RowsOfAsync(client, clinicId, "feature.changed"));

        // Clearing the override is a change too: the switch goes back to the deployment's value, and the trail says so.
        Assert.Equal(HttpStatusCode.OK, (await SetFeatureAsync(client, clinicId, FeatureKeys.TeamManagement, null)).StatusCode);
        var entries = await RowsOfAsync(client, clinicId, "feature.changed");
        Assert.Equal(2, entries.Length);
        var cleared = entries
            .Select(e => e.GetProperty("details"))
            .Single(d => d.GetProperty("to").ValueKind == JsonValueKind.Null);
        Assert.Equal(FeatureKeys.TeamManagement, cleared.GetProperty("key").GetString());
        Assert.True(cleared.GetProperty("from").GetBoolean());
    }

    // The refusal stays, and a refused request leaves nothing behind.
    [Fact]
    public async Task A_platform_key_is_refused_and_leaves_no_audit_entry()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        var console = await ConsoleWithClinicAsync(factory);
        using var client = console.Client;

        var refused = await SetFeatureAsync(client, console.ClinicId, FeatureKeys.OnlinePayments, true);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("VALIDATION_FAILED", problem.GetProperty("code").GetString());
        Assert.Contains(FeatureKeys.OnlinePayments, problem.GetProperty("errors").GetProperty("features")[0].GetString());
        Assert.Empty(await RowsOfAsync(client, console.ClinicId, "feature.changed"));
    }
    // Every action the console takes leaves a row with who, when, which clinic, and what changed.
    [Fact]
    public async Task Creating_a_clinic_is_written_down()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        var console = await ConsoleAsync(factory);
        using var client = console.Client;

        var created = await client.PostAsJsonAsync("/api/v1/console/clinics", new
        {
            nameAr = "عيادة جديدة",
            nameEn = "New Clinic",
            addressAr = "شارع",
            addressEn = "Street",
            city = "Giza",
            phone = "+20221111112",
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var clinicId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var row = Assert.Single(await RowsOfAsync(client, clinicId, "clinic.created"));
        var details = AssertRow(row, "clinic.created", console.Email, clinicId, factory);
        Assert.Equal("New Clinic", details.GetProperty("nameEn").GetString());
        Assert.Equal("Giza", details.GetProperty("city").GetString());
        Assert.False(string.IsNullOrWhiteSpace(details.GetProperty("slug").GetString()));
    }

    [Fact]
    public async Task Suspending_and_activating_a_clinic_are_written_down()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        var console = await ConsoleWithClinicAsync(factory);
        using var client = console.Client;

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/v1/console/clinics/{console.ClinicId}/suspend", null)).StatusCode);
        var suspended = AssertRow(
            Assert.Single(await RowsOfAsync(client, console.ClinicId, "clinic.suspended")),
            "clinic.suspended", console.Email, console.ClinicId, factory);
        Assert.True(suspended.GetProperty("from").GetBoolean());
        Assert.False(suspended.GetProperty("to").GetBoolean());

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/v1/console/clinics/{console.ClinicId}/activate", null)).StatusCode);
        var activated = AssertRow(
            Assert.Single(await RowsOfAsync(client, console.ClinicId, "clinic.activated")),
            "clinic.activated", console.Email, console.ClinicId, factory);
        Assert.False(activated.GetProperty("from").GetBoolean());
        Assert.True(activated.GetProperty("to").GetBoolean());
    }

    [Fact]
    public async Task Adding_a_person_to_a_clinic_is_written_down()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        var console = await ConsoleWithClinicAsync(factory);
        using var client = console.Client;

        var added = await client.PostAsJsonAsync($"/api/v1/admin/clinics/{console.ClinicId}/users", new
        {
            phone = "+201000000901",
            fullName = "Nour Adel",
            role = "ClinicStaff",
        });
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        var userId = (await added.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var details = AssertRow(
            Assert.Single(await RowsOfAsync(client, console.ClinicId, "clinic.member.added")),
            "clinic.member.added", console.Email, console.ClinicId, factory);
        Assert.Equal(userId, details.GetProperty("userId").GetGuid());
        Assert.Equal("ClinicStaff", details.GetProperty("role").GetString());
        Assert.False(details.GetProperty("isAdmin").GetBoolean());
        Assert.False(details.GetProperty("existingAccount").GetBoolean());
    }

    [Fact]
    public async Task Changing_the_password_is_written_down_without_the_password()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        var phone = await CreateAdminAsync(factory, NewPhone());
        using var client = factory.CreateClient();
        var (challengeToken, secret) = await StartSignInAsync(client, factory, phone);
        var signIn = await client.PostAsJsonAsync("/api/v1/console/session/totp", new { challengeToken, code = CodeAt(factory, secret) });
        var token = (await signIn.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;

        // A later step: the code that signed in cannot be used a second time.
        factory.Clock.Advance(TimeSpan.FromSeconds(31));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var change = await client.PostAsJsonAsync("/api/v1/console/session/password", new
        {
            currentPassword = Password,
            totpCode = CodeAt(factory, secret),
            newPassword = "a-new-console-password",
        });
        Assert.Equal(HttpStatusCode.NoContent, change.StatusCode);

        // A password change belongs to the platform admin, not to a clinic.
        var details = AssertRow(
            Assert.Single(await RowsOfActorAsync(client, "admin.password.changed", EmailFor(phone))),
            "admin.password.changed", EmailFor(phone), null, factory);
        Assert.NotEqual(Guid.Empty, details.GetProperty("userId").GetGuid());
        // Nothing about the password itself is ever written down.
        Assert.False(details.TryGetProperty("password", out _));
        Assert.False(details.TryGetProperty("newPassword", out _));
        Assert.DoesNotContain("a-new-console-password", details.GetRawText());
    }
    // The clinic admin holds the clinic's money permissions: handing that over is the change to look back at.
    [Fact]
    public async Task Promoting_and_demoting_a_clinic_admin_is_written_down()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        var console = await ConsoleWithClinicAsync(factory);
        using var client = console.Client;
        var userId = await AddStaffAsync(client, console.ClinicId, "+201000000911");

        Assert.Equal(
            HttpStatusCode.OK,
            (await client.PatchAsJsonAsync($"/api/v1/admin/users/{userId}/admin", new { isAdmin = true })).StatusCode);

        var promoted = AssertRow(
            Assert.Single(await RowsOfAsync(client, console.ClinicId, "clinic.admin.changed")),
            "clinic.admin.changed", console.Email, console.ClinicId, factory);
        Assert.Equal(userId, promoted.GetProperty("userId").GetGuid());
        Assert.False(promoted.GetProperty("from").GetBoolean());
        Assert.True(promoted.GetProperty("to").GetBoolean());

        // The flag is already what was asked for: nothing changed, so nothing is written.
        Assert.Equal(
            HttpStatusCode.OK,
            (await client.PatchAsJsonAsync($"/api/v1/admin/users/{userId}/admin", new { isAdmin = true })).StatusCode);
        Assert.Single(await RowsOfAsync(client, console.ClinicId, "clinic.admin.changed"));

        Assert.Equal(
            HttpStatusCode.OK,
            (await client.PatchAsJsonAsync($"/api/v1/admin/users/{userId}/admin", new { isAdmin = false })).StatusCode);
        var demoted = (await RowsOfAsync(client, console.ClinicId, "clinic.admin.changed"))
            .Single(r => r.GetProperty("details").GetProperty("to").GetBoolean() == false)
            .GetProperty("details");
        Assert.True(demoted.GetProperty("from").GetBoolean());
    }

    // An account switched off loses its sessions, whoever it is: a clinic's person or another platform admin.
    [Fact]
    public async Task Deactivating_and_activating_an_account_is_written_down()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        var console = await ConsoleWithClinicAsync(factory);
        using var client = console.Client;
        var userId = await AddStaffAsync(client, console.ClinicId, "+201000000912");

        Assert.Equal(
            HttpStatusCode.OK,
            (await client.PatchAsJsonAsync($"/api/v1/admin/users/{userId}/active", new { isActive = false })).StatusCode);

        var off = AssertRow(
            Assert.Single(await RowsOfActorAsync(client, "user.deactivated", console.Email)),
            "user.deactivated", console.Email, null, factory);
        Assert.Equal(userId, off.GetProperty("userId").GetGuid());
        Assert.Equal("ClinicStaff", off.GetProperty("role").GetString());
        Assert.True(off.GetProperty("from").GetBoolean());
        Assert.False(off.GetProperty("to").GetBoolean());

        // Already off: nothing changed, so nothing is written.
        Assert.Equal(
            HttpStatusCode.OK,
            (await client.PatchAsJsonAsync($"/api/v1/admin/users/{userId}/active", new { isActive = false })).StatusCode);
        Assert.Single(await RowsOfActorAsync(client, "user.deactivated", console.Email));

        Assert.Equal(
            HttpStatusCode.OK,
            (await client.PatchAsJsonAsync($"/api/v1/admin/users/{userId}/active", new { isActive = true })).StatusCode);
        var on = AssertRow(
            Assert.Single(await RowsOfActorAsync(client, "user.activated", console.Email)),
            "user.activated", console.Email, null, factory);
        Assert.False(on.GetProperty("from").GetBoolean());
        Assert.True(on.GetProperty("to").GetBoolean());
    }

    // The membership row is deleted, so the audit row is the only trace left of who was there and as what.
    [Fact]
    public async Task Removing_a_member_keeps_a_trace_of_what_was_removed()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        var console = await ConsoleWithClinicAsync(factory);
        using var client = console.Client;
        var userId = await AddStaffAsync(client, console.ClinicId, "+201000000913", isAdmin: true);

        var removed = await client.DeleteAsync($"/api/v1/admin/users/{userId}/clinics/{console.ClinicId}");
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);

        var details = AssertRow(
            Assert.Single(await RowsOfAsync(client, console.ClinicId, "clinic.member.removed")),
            "clinic.member.removed", console.Email, console.ClinicId, factory);
        Assert.Equal(userId, details.GetProperty("userId").GetGuid());
        Assert.Equal("ClinicStaff", details.GetProperty("role").GetString());
        Assert.True(details.GetProperty("isClinicAdmin").GetBoolean());

        // The membership is gone, so the same removal a second time is not found.
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.DeleteAsync($"/api/v1/admin/users/{userId}/clinics/{console.ClinicId}")).StatusCode);
    }

    // QA C-19: the console could change a clinic's switches and suspend it, and nothing else, so a clinic whose phone
    // number could not be reached stayed that way for patients and support, with no screen to correct it.
    [Fact]
    public async Task The_console_corrects_a_clinic_row_and_records_what_it_replaced()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: WithKeys());
        var phone = await CreateAdminAsync(factory, NewPhone());
        using var client = factory.CreateClient();
        var (challengeToken, secret) = await StartSignInAsync(client, factory, phone);
        var verify = await client.PostAsJsonAsync("/api/v1/console/session/totp", new { challengeToken, code = CodeFor(secret) });
        var session = await verify.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.GetProperty("token").GetString());

        var created = await client.PostAsJsonAsync("/api/v1/console/clinics", new
        {
            nameAr = "عيادة",
            nameEn = "Clinic to correct",
            addressAr = "شارع",
            addressEn = "Street",
            city = "Cairo",
            phone = "0221234567",
            slug = "clinic-to-correct",
            timezone = "Africa/Tripoli",
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var clinic = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = clinic.GetProperty("id").GetString();
        // The clinic's line is stored as a number, not as it was typed.
        Assert.Equal("+20221234567", clinic.GetProperty("phone").GetString());

        var updated = await client.PutAsJsonAsync($"/api/v1/console/clinics/{id}", new
        {
            nameAr = "عيادة مصححة",
            nameEn = "Clinic corrected",
            addressAr = "شارع آخر",
            addressEn = "Another street",
            city = "Mansoura",
            phone = "0501234567",
        });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var body = await updated.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("+20501234567", body.GetProperty("phone").GetString());
        Assert.Equal("Mansoura", body.GetProperty("city").GetString());
        // The governorate follows the new city, the short link it already publishes is untouched, and a form that
        // carried no time zone did not move the clinic back to the platform default.
        Assert.Equal("Dakahlia", body.GetProperty("region").GetString());
        Assert.Equal("clinic-to-correct", body.GetProperty("slug").GetString());
        Assert.Equal("Africa/Tripoli", body.GetProperty("timezone").GetString());

        // The change is in the clinic's audit trail, with the phone it replaced.
        var trail = await client.GetFromJsonAsync<JsonElement>($"/api/v1/console/audit?clinicId={id}");
        var entry = trail.GetProperty("items").EnumerateArray().First(e => e.GetProperty("action").GetString() == "clinic.updated");
        var details = entry.GetProperty("details").GetRawText();
        Assert.Contains("+20221234567", details);
        Assert.Contains("+20501234567", details);

        // "123" is not a phone number on an edit either (the create rules apply here too).
        var notAPhone = await client.PutAsJsonAsync($"/api/v1/console/clinics/{id}", new
        {
            nameAr = "عيادة",
            nameEn = "Clinic corrected",
            addressAr = "شارع",
            addressEn = "Street",
            city = "Cairo",
            phone = "123",
        });
        Assert.Equal(HttpStatusCode.BadRequest, notAPhone.StatusCode);
        var refused = await notAPhone.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("VALIDATION_FAILED", refused.GetProperty("code").GetString());
        Assert.True(refused.GetProperty("errors").TryGetProperty("phone", out _), "the phone field carries the reason");

        // A city the platform does not serve is refused, like it is on create.
        var bad = await client.PutAsJsonAsync($"/api/v1/console/clinics/{id}", new
        {
            nameAr = "عيادة",
            nameEn = "Clinic corrected",
            addressAr = "شارع",
            addressEn = "Street",
            city = "Nowhere",
            phone = "0501234567",
        });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("VALIDATION_FAILED", (await bad.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        // An unknown clinic is a 404, not a new clinic.
        var missing = await client.PutAsJsonAsync($"/api/v1/console/clinics/{Guid.NewGuid()}", new
        {
            nameAr = "عيادة",
            nameEn = "Clinic",
            addressAr = "شارع",
            addressEn = "Street",
            city = "Cairo",
            phone = "0221234567",
        });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }
}
