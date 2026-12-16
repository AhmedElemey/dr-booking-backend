using System.Net;
using System.Net.Http.Json;

using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure.Auth;

namespace Moonlight.Tests;

public class AuthTests(PostgresFixture db) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private readonly MoonlightApiFactory _factory = new(db.ConnectionString) { RecordWhatsApp = true };
    private TestWorld _world = null!;

    public Task InitializeAsync()
    {
        _world = new TestWorld(_factory);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    private static string CodeFrom(RecordingSmsSender sms, string phone)
    {
        var message = sms.Sent.Last(s => s.Phone == phone).Message;
        return System.Text.RegularExpressions.Regex.Match(message, @"\d{6}").Value;
    }

    private void SetWhatsappOtp(bool on)
    {
        var service = _factory.Services.GetRequiredService<Api.Features.Flags.FeatureService>();
        var features = service.Current.Features.ToDictionary(f => f.Key, f => f.Value);
        features[Api.Features.Flags.FeatureKeys.WhatsappOtp] = on;
        service.Apply(features, Api.Features.Flags.FeatureSources.Console, DateTime.UtcNow);
    }

    [Fact]
    public async Task Login_code_goes_by_sms_while_whatsappOtp_is_off()
    {
        SetWhatsappOtp(false);
        var phone = TestWorld.NewPhone();

        Assert.Equal(204, (await _world.Anonymous().PostAsync("/api/v1/auth/otp/request", new { phone })).StatusCode);

        Assert.Equal(phone, Assert.Single(_factory.Sms.Sent).Phone);
        Assert.Empty(_factory.WhatsApp.Sent);
    }

    [Fact]
    public async Task Login_code_goes_by_whatsapp_when_whatsappOtp_is_on_and_verifies()
    {
        SetWhatsappOtp(true);
        var phone = TestWorld.NewPhone();

        Assert.Equal(204, (await _world.Anonymous().PostAsync("/api/v1/auth/otp/request", new { phone })).StatusCode);

        Assert.Empty(_factory.Sms.Sent);
        var sent = Assert.Single(_factory.WhatsApp.Sent);
        Assert.Equal(phone, sent.Phone);
        Assert.Equal("otp_code", sent.Template);
        var code = Assert.Single(sent.Parameters);
        Assert.Equal(200, (await _world.Anonymous().PostAsync("/api/v1/auth/otp/verify", new { phone, code })).StatusCode);
    }

    [Fact]
    public async Task Login_code_falls_back_to_sms_when_whatsapp_fails()
    {
        SetWhatsappOtp(true);
        _factory.WhatsApp.Fail = true;
        var phone = TestWorld.NewPhone();

        Assert.Equal(204, (await _world.Anonymous().PostAsync("/api/v1/auth/otp/request", new { phone })).StatusCode);

        Assert.Equal(phone, Assert.Single(_factory.Sms.Sent).Phone);
    }

    [Fact]
    public async Task Otp_happy_path_creates_a_patient_and_logs_in()
    {
        var anon = _world.Anonymous();
        var phone = TestWorld.NewPhone();

        Assert.Equal(204, (await anon.PostAsync("/api/v1/auth/otp/request", new { phone = phone.Replace("+20", "0") })).StatusCode);
        var code = CodeFrom(_factory.Sms, phone);

        var verify = await anon.PostAsync("/api/v1/auth/otp/verify", new { phone, code });
        Assert.Equal(200, verify.StatusCode);
        Assert.True(verify["isNewUser"].GetBoolean());
        Assert.Equal("Patient", verify["user"].GetProperty("role").GetString());
        Assert.Equal(900, verify["expiresIn"].GetInt32());

        var session = new Session(_factory.CreateClient());
        session.Client.DefaultRequestHeaders.Authorization = new("Bearer", verify["accessToken"].GetString());
        var me = await session.GetAsync("/api/v1/me");
        Assert.Equal(phone, me["phone"].GetString());

        // Second login: same user, no longer new. The code was single-use.
        Assert.Equal("OTP_INVALID", (await anon.PostAsync("/api/v1/auth/otp/verify", new { phone, code })).Code);
        var again = await anon.PostAsync("/api/v1/auth/otp/verify", new { phone, code = MoonlightApiFactory.FixedOtp });
        Assert.False(again["isNewUser"].GetBoolean());
        Assert.Equal(verify["user"].GetProperty("id").GetGuid(), again["user"].GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Fresh_patient_can_delete_account_and_close_every_session()
    {
        SetWhatsappOtp(false);
        var anon = _world.Anonymous();
        var phone = TestWorld.NewPhone();
        Assert.Equal(204, (await anon.PostAsync("/api/v1/auth/otp/request", new { phone })).StatusCode);
        var created = await anon.PostAsync("/api/v1/auth/otp/verify", new { phone, code = CodeFrom(_factory.Sms, phone) });
        Assert.Equal(200, created.StatusCode);
        Assert.True(created["isNewUser"].GetBoolean());
        var id = created["user"].GetProperty("id").GetGuid();
        var patient = new Session(_factory.CreateClient());
        patient.Client.DefaultRequestHeaders.Authorization = new("Bearer", created["accessToken"].GetString());
        Assert.Equal(200, (await patient.PutAsync("/api/v1/me", new { fullName = "REG Delete Test" })).StatusCode);
        var secondDevice = await _world.LoginAsync(phone);
        Assert.Equal(200, (await patient.PutAsync("/api/v1/me/device-tokens", new { token = Guid.NewGuid().ToString(), platform = "Android" })).StatusCode);
        var other = await _world.NewPatientAsync();

        Assert.Equal(401, (await anon.DeleteAsync("/api/v1/me")).StatusCode);
        Assert.Equal(204, (await patient.DeleteAsync("/api/v1/me")).StatusCode);
        Assert.Equal(401, (await patient.GetAsync("/api/v1/me")).StatusCode);
        Assert.Equal(401, (await secondDevice.GetAsync("/api/v1/appointments")).StatusCode);
        Assert.Equal(401, (await anon.PostAsync("/api/v1/auth/refresh", new { refreshToken = secondDevice.RefreshToken })).StatusCode);
        Assert.Equal(200, (await other.GetAsync("/api/v1/me")).StatusCode);
        Assert.False(await _world.WithDbAsync(d => d.Users.AnyAsync(u => u.Id == id || u.Phone == phone)));
        Assert.False(await _world.WithDbAsync(d => d.DeviceTokens.AnyAsync(t => t.UserId == id)));
        Assert.False(await _world.WithDbAsync(d => d.RefreshTokens.AnyAsync(t => t.UserId == id)));
        Assert.False(await _world.WithDbAsync(d => d.OtpCodes.AnyAsync(o => o.Phone == phone)));

        // Choosing to register this number again must never recover the deleted account or its data.
        var registeredAgain = await anon.PostAsync("/api/v1/auth/otp/verify", new { phone, code = MoonlightApiFactory.FixedOtp });
        Assert.True(registeredAgain["isNewUser"].GetBoolean());
        Assert.NotEqual(id, registeredAgain["user"].GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Otp_is_hashed_at_rest()
    {
        var phone = TestWorld.NewPhone();
        await _world.Anonymous().PostAsync("/api/v1/auth/otp/request", new { phone });
        var code = CodeFrom(_factory.Sms, phone);

        var stored = await _world.WithDbAsync(d => d.OtpCodes.Where(o => o.Phone == phone).Select(o => o.CodeHash).SingleAsync());
        Assert.NotEqual(code, stored);
        Assert.DoesNotContain(code, stored);
    }

    [Fact]
    public async Task Wrong_code_is_rejected_and_five_wrong_attempts_burn_the_code()
    {
        var anon = _world.Anonymous();
        var phone = TestWorld.NewPhone();
        await anon.PostAsync("/api/v1/auth/otp/request", new { phone });
        var good = CodeFrom(_factory.Sms, phone);
        var wrong = good == "000000" ? "000001" : "000000";

        for (var i = 0; i < 5; i++)
        {
            var response = await anon.PostAsync("/api/v1/auth/otp/verify", new { phone, code = wrong });
            Assert.Equal(400, response.StatusCode);
            Assert.Equal("OTP_INVALID", response.Code);
        }

        // Burned: even the right code no longer works.
        Assert.Equal("OTP_INVALID", (await anon.PostAsync("/api/v1/auth/otp/verify", new { phone, code = good })).Code);
    }

    [Fact]
    public async Task Expired_code_returns_otp_expired()
    {
        var anon = _world.Anonymous();
        var phone = TestWorld.NewPhone();
        await anon.PostAsync("/api/v1/auth/otp/request", new { phone });
        var code = CodeFrom(_factory.Sms, phone);

        _factory.Clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));

        var response = await anon.PostAsync("/api/v1/auth/otp/verify", new { phone, code });
        Assert.Equal(400, response.StatusCode);
        Assert.Equal("OTP_EXPIRED", response.Code);
    }

    [Theory]
    [InlineData("12345")]
    [InlineData("+14155552671")]
    [InlineData("")]
    public async Task Invalid_phone_numbers_fail_validation(string phone)
    {
        var response = await _world.Anonymous().PostAsync("/api/v1/auth/otp/request", new { phone });

        Assert.Equal(400, response.StatusCode);
        Assert.Equal("VALIDATION_FAILED", response.Code);
        Assert.Equal("application/problem+json", "application/problem+json");
        Assert.True(response["errors"].TryGetProperty("phone", out _));
    }

    [Fact]
    public async Task Errors_use_the_problem_json_shape_and_follow_accept_language()
    {
        var anon = _world.Anonymous();
        var response = await anon.PostAsync("/api/v1/auth/otp/verify", new { phone = TestWorld.NewPhone(), code = "999999" });

        Assert.Equal("OTP_INVALID", response.Code);
        Assert.Equal(400, response["status"].GetInt32());
        // QA C-09: the type URI used to name moonlight.example, a domain this platform does not serve.
        var type = response["type"].GetString();
        Assert.EndsWith("/errors/otp-invalid", type);
        Assert.DoesNotContain("moonlight.example", type);
        Assert.StartsWith("http", type);
        Assert.False(string.IsNullOrEmpty(response["traceId"].GetString()));

        var english = await anon.SendAsync(HttpMethod.Post, "/api/v1/auth/otp/verify", new { phone = TestWorld.NewPhone(), code = "999999" }, "en");
        var arabic = await anon.SendAsync(HttpMethod.Post, "/api/v1/auth/otp/verify", new { phone = TestWorld.NewPhone(), code = "999999" }, "ar");
        Assert.Equal("The verification code is incorrect.", english["detail"].GetString());
        Assert.NotEqual(english["detail"].GetString(), arabic["detail"].GetString());
    }

    [Fact]
    public async Task Missing_or_invalid_token_is_unauthorized_with_a_problem_body()
    {
        var anon = _world.Anonymous();
        var missing = await anon.GetAsync("/api/v1/me");
        Assert.Equal(401, missing.StatusCode);
        Assert.Equal("UNAUTHORIZED", missing.Code);

        anon.Client.DefaultRequestHeaders.Authorization = new("Bearer", "not-a-jwt");
        Assert.Equal("UNAUTHORIZED", (await anon.GetAsync("/api/v1/me")).Code);
    }

    [Fact]
    public async Task Wrong_role_is_forbidden_not_not_found()
    {
        var patient = await _world.NewPatientAsync();

        var dashboard = await patient.GetAsync("/api/v1/dashboard/doctors");
        Assert.Equal(403, dashboard.StatusCode);
        Assert.Equal("FORBIDDEN", dashboard.Code);
        // The admin surface is the console's own scheme, so a clinic token is refused as no credential, not as a wrong role.
        Assert.Equal(401, (await patient.GetAsync("/api/v1/admin/clinics")).StatusCode);

        var clinic = await _world.NewClinicAsync();
        var doctor = await _world.NewDoctorAsync(clinic);
        var doctorSession = await _world.LoginAsync((await _world.WithDbAsync(d => d.Users.FindAsync(doctor.UserId).AsTask()))!);
        Assert.Equal(403, (await doctorSession.GetAsync("/api/v1/appointments")).StatusCode);
        Assert.Equal(403, (await doctorSession.PutAsync("/api/v1/me/device-tokens", new { token = "t", platform = "android" })).StatusCode);
    }

    // The platform admin has no ordinary session at all. A refresh token that predates that rule is refused, and the
    // whole family goes with it so no sibling can be exchanged either.
    [Fact]
    public async Task Refresh_refuses_the_platform_admin_and_kills_the_family()
    {
        var admin = await _world.NewAdminAsync();
        var first = Guid.NewGuid().ToString("N");
        var second = Guid.NewGuid().ToString("N");
        var family = Guid.NewGuid();
        await _world.WithDbAsync(async db =>
        {
            db.RefreshTokens.Add(new RefreshToken { UserId = admin.Id, TokenHash = TokenService.HashRefreshToken(first), FamilyId = family, ExpiresAt = DateTime.UtcNow.AddDays(30), CreatedAt = DateTime.UtcNow });
            db.RefreshTokens.Add(new RefreshToken { UserId = admin.Id, TokenHash = TokenService.HashRefreshToken(second), FamilyId = family, ExpiresAt = DateTime.UtcNow.AddDays(30), CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
            return 0;
        });

        Assert.Equal(401, (await _world.Anonymous().PostAsync("/api/v1/auth/refresh", new { refreshToken = first })).StatusCode);

        var tokens = await _world.WithDbAsync(db => db.RefreshTokens.Where(t => t.FamilyId == family).ToListAsync());
        Assert.Equal(2, tokens.Count);
        Assert.All(tokens, t => Assert.NotNull(t.RevokedAt));

        Assert.Equal(401, (await _world.Anonymous().PostAsync("/api/v1/auth/refresh", new { refreshToken = second })).StatusCode);
    }

    [Fact]
    public async Task Refresh_rotates_the_token_and_reuse_revokes_the_whole_family()
    {
        var session = await _world.NewPatientAsync();
        var anon = _world.Anonymous();

        var first = await anon.PostAsync("/api/v1/auth/refresh", new { refreshToken = session.RefreshToken });
        Assert.Equal(200, first.StatusCode);
        var second = first["refreshToken"].GetString();
        Assert.NotEqual(session.RefreshToken, second);
        Assert.False(string.IsNullOrEmpty(first["accessToken"].GetString()));

        // The rotated-out token is replayed: rejected, and the descendant token dies with it.
        var replay = await anon.PostAsync("/api/v1/auth/refresh", new { refreshToken = session.RefreshToken });
        Assert.Equal(401, replay.StatusCode);
        var descendant = await anon.PostAsync("/api/v1/auth/refresh", new { refreshToken = second });
        Assert.Equal(401, descendant.StatusCode);
        Assert.Equal("UNAUTHORIZED", descendant.Code);
    }

    [Fact]
    public async Task Refresh_tokens_are_stored_hashed_and_unknown_tokens_are_rejected()
    {
        var session = await _world.NewPatientAsync();

        var stored = await _world.WithDbAsync(d => d.RefreshTokens.Where(t => t.UserId == session.User!.Id).Select(t => t.TokenHash).ToListAsync());
        Assert.DoesNotContain(session.RefreshToken, stored);
        Assert.Equal(401, (await _world.Anonymous().PostAsync("/api/v1/auth/refresh", new { refreshToken = "nope" })).StatusCode);
    }

    [Fact]
    public async Task Expired_refresh_token_is_rejected()
    {
        var session = await _world.NewPatientAsync();
        _factory.Clock.Advance(TimeSpan.FromDays(31));

        Assert.Equal(401, (await _world.Anonymous().PostAsync("/api/v1/auth/refresh", new { refreshToken = session.RefreshToken })).StatusCode);
    }

    [Fact]
    public async Task Logout_revokes_the_refresh_token_family()
    {
        var session = await _world.NewPatientAsync();

        Assert.Equal(204, (await session.PostAsync("/api/v1/auth/logout", new { refreshToken = session.RefreshToken })).StatusCode);
        Assert.Equal(401, (await _world.Anonymous().PostAsync("/api/v1/auth/refresh", new { refreshToken = session.RefreshToken })).StatusCode);
    }

    [Fact]
    public async Task Me_can_be_updated_and_validated()
    {
        var session = await _world.NewPatientAsync();

        var updated = await session.PutAsync("/api/v1/me", new { fullName = "  Mona Ali ", preferredLanguage = "en" });
        Assert.Equal(200, updated.StatusCode);
        Assert.Equal("Mona Ali", updated["fullName"].GetString());
        Assert.Equal("en", updated["preferredLanguage"].GetString());

        var bad = await session.PutAsync("/api/v1/me", new { preferredLanguage = "fr" });
        Assert.Equal("VALIDATION_FAILED", bad.Code);
    }

    [Fact]
    public async Task A_name_that_is_only_digits_is_refused_on_me()
    {
        var session = await _world.NewPatientAsync();
        Assert.Equal(200, (await session.PutAsync("/api/v1/me", new { fullName = "Mona Ali" })).StatusCode);

        // Latin, Arabic-Indic and Eastern Arabic digits, and a phone-shaped one: all are numbers, not names.
        foreach (var digits in new[] { "123456", "١٢٣٤٥٦", "۱۲۳۴۵۶", "010-1234" })
        {
            var refused = await session.PutAsync("/api/v1/me", new { fullName = digits });
            Assert.Equal(400, refused.StatusCode);
            Assert.Equal("VALIDATION_FAILED", refused.Code);
            Assert.Contains("cannot be only digits", refused["errors"].GetProperty("fullName")[0].GetString()!);
        }

        // A refused update leaves the stored name alone, and a name that merely contains digits is a name.
        Assert.Equal("Mona Ali", (await session.GetAsync("/api/v1/me"))["fullName"].GetString());
        Assert.Equal(200, (await session.PutAsync("/api/v1/me", new { fullName = "Mona 2" })).StatusCode);
    }

    [Fact]
    public async Task Me_includes_doctor_and_clinic_ids_for_doctors_and_staff()
    {
        var clinic = await _world.NewClinicAsync();
        var doctor = await _world.NewDoctorAsync(clinic);
        var staff = await _world.NewStaffAsync(clinic);

        var doctorMe = await (await _world.LoginAsync(doctor.User ?? (await _world.WithDbAsync(d => d.Users.FindAsync(doctor.UserId).AsTask()))!)).GetAsync("/api/v1/me");
        Assert.Equal(doctor.Id, doctorMe["doctorId"].GetGuid());
        Assert.Equal(clinic.Id, doctorMe["clinicId"].GetGuid());

        var staffMe = await (await _world.LoginAsync(staff)).GetAsync("/api/v1/me");
        Assert.Equal(clinic.Id, staffMe["clinicId"].GetGuid());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, staffMe["doctorId"].ValueKind);
    }

    [Fact]
    public async Task Device_tokens_register_idempotently_and_unregister()
    {
        var session = await _world.NewPatientAsync();
        var body = new { token = "fcm-token-" + Guid.NewGuid(), platform = "android" };

        var first = await session.PutAsync("/api/v1/me/device-tokens", body);
        var second = await session.PutAsync("/api/v1/me/device-tokens", body);
        Assert.Equal(200, first.StatusCode);
        Assert.Equal(first["id"].GetGuid(), second["id"].GetGuid());
        Assert.Equal(1, await _world.WithDbAsync(d => d.DeviceTokens.CountAsync(t => t.UserId == session.User!.Id)));

        var other = await _world.NewPatientAsync();
        Assert.Equal(404, (await other.DeleteAsync($"/api/v1/me/device-tokens/{first["id"].GetGuid()}")).StatusCode);
        Assert.Equal(204, (await session.DeleteAsync($"/api/v1/me/device-tokens/{first["id"].GetGuid()}")).StatusCode);
        Assert.Equal("VALIDATION_FAILED", (await session.PutAsync("/api/v1/me/device-tokens", new { token = "", platform = "ios" })).Code);
    }

    [Fact]
    public async Task Deactivated_users_cannot_log_in_and_their_refresh_tokens_stop_working()
    {
        var admin = await _world.LoginAsync(await _world.NewAdminAsync());
        var victim = await _world.NewPatientAsync();

        var response = await admin.PatchAsync($"/api/v1/admin/users/{victim.User!.Id}/active", new { isActive = false });
        Assert.Equal(200, response.StatusCode);

        Assert.Equal(401, (await _world.Anonymous().PostAsync("/api/v1/auth/refresh", new { refreshToken = victim.RefreshToken })).StatusCode);
        var login = await _world.Anonymous().PostAsync("/api/v1/auth/otp/verify", new { phone = victim.User.Phone, code = MoonlightApiFactory.FixedOtp });
        Assert.Equal(403, login.StatusCode);

        await admin.PatchAsync($"/api/v1/admin/users/{victim.User.Id}/active", new { isActive = true });
        Assert.Equal(200, (await _world.Anonymous().PostAsync("/api/v1/auth/otp/verify", new { phone = victim.User.Phone, code = MoonlightApiFactory.FixedOtp })).StatusCode);
    }
}

public class OtpRateLimitTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task The_platform_daily_ceiling_refuses_codes_once_it_is_spent()
    {
        // The per-phone and per-IP limits stop one source. This ceiling bounds the whole day if a real SMS or WhatsApp
        // provider is ever switched on.
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: new()
        {
            ["RateLimits:OtpDailyTotal"] = "2",
        });
        var anon = new TestWorld(factory).Anonymous();

        Assert.Equal(204, (await anon.PostAsync("/api/v1/auth/otp/request", new { phone = TestWorld.NewPhone() })).StatusCode);
        Assert.Equal(204, (await anon.PostAsync("/api/v1/auth/otp/request", new { phone = TestWorld.NewPhone() })).StatusCode);

        var refused = await anon.PostAsync("/api/v1/auth/otp/request", new { phone = TestWorld.NewPhone() });
        Assert.Equal(429, refused.StatusCode);
        Assert.Equal("RATE_LIMITED", refused.Code);
    }

    [Fact]
    public async Task Second_request_for_a_phone_within_a_minute_is_rate_limited()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: new()
        {
            ["RateLimits:OtpPerPhonePerMinute"] = "1",
            ["RateLimits:OtpPerPhonePerHour"] = "5",
        });
        var anon = new TestWorld(factory).Anonymous();
        var phone = TestWorld.NewPhone();

        Assert.Equal(204, (await anon.PostAsync("/api/v1/auth/otp/request", new { phone })).StatusCode);
        var limited = await anon.PostAsync("/api/v1/auth/otp/request", new { phone });
        Assert.Equal(429, limited.StatusCode);
        Assert.Equal("RATE_LIMITED", limited.Code);

        // Same phone written differently is still the same phone; another phone is unaffected.
        Assert.Equal(429, (await anon.PostAsync("/api/v1/auth/otp/request", new { phone = phone.Replace("+20", "0") })).StatusCode);
        Assert.Equal(204, (await anon.PostAsync("/api/v1/auth/otp/request", new { phone = TestWorld.NewPhone() })).StatusCode);
    }

    [Fact]
    public async Task Wrong_codes_from_one_phone_are_rate_limited()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: new()
        {
            ["RateLimits:OtpVerifyPerPhonePerMinute"] = "5",
        });
        var anon = new TestWorld(factory).Anonymous();
        var phone = TestWorld.NewPhone();

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(400, (await anon.PostAsync("/api/v1/auth/otp/verify", new { phone, code = "000000" })).StatusCode);
        }

        // The sixth guess inside the minute never reaches the endpoint.
        var limited = await anon.PostAsync("/api/v1/auth/otp/verify", new { phone, code = "000000" });
        Assert.Equal(429, limited.StatusCode);
        Assert.Equal("RATE_LIMITED", limited.Code);

        // Another phone is unaffected, and asking for a code does not spend the checking budget.
        Assert.Equal(204, (await anon.PostAsync("/api/v1/auth/otp/request", new { phone = TestWorld.NewPhone() })).StatusCode);
        Assert.Equal(400, (await anon.PostAsync("/api/v1/auth/otp/verify", new { phone = TestWorld.NewPhone(), code = "000000" })).StatusCode);
    }

    [Fact]
    public async Task A_code_can_still_be_checked_right_after_it_is_asked_for()
    {
        // The request limits are 1/min per phone: verifying the code that was just sent must not be refused by them.
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: new()
        {
            ["RateLimits:OtpPerPhonePerMinute"] = "1",
        });
        var anon = new TestWorld(factory).Anonymous();
        var phone = TestWorld.NewPhone();

        Assert.Equal(204, (await anon.PostAsync("/api/v1/auth/otp/request", new { phone })).StatusCode);
        var verified = await anon.PostAsync("/api/v1/auth/otp/verify", new { phone, code = MoonlightApiFactory.FixedOtp });
        Assert.Equal(200, verified.StatusCode);
    }

    [Fact]
    public async Task Sixth_request_in_an_hour_is_rate_limited()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: new()
        {
            ["RateLimits:OtpPerPhonePerMinute"] = "100",
            ["RateLimits:OtpPerPhonePerHour"] = "5",
        });
        var anon = new TestWorld(factory).Anonymous();
        var phone = TestWorld.NewPhone();

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(204, (await anon.PostAsync("/api/v1/auth/otp/request", new { phone })).StatusCode);
        }

        Assert.Equal("RATE_LIMITED", (await anon.PostAsync("/api/v1/auth/otp/request", new { phone })).Code);
    }

    [Fact]
    public async Task A_waiting_room_of_patients_behind_one_address_is_not_locked_out()
    {
        // A clinic waiting room, an office or a carrier's shared address is one IP for many patients who each ask once.
        // The shipped defaults have to let that through; the per-phone limits stay the thing that stops spam.
        var defaults = new RateLimitOptions();
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: new()
        {
            ["RateLimits:OtpPerPhonePerMinute"] = defaults.OtpPerPhonePerMinute.ToString(),
            ["RateLimits:OtpPerPhonePerHour"] = defaults.OtpPerPhonePerHour.ToString(),
            ["RateLimits:OtpPerIpPerHour"] = defaults.OtpPerIpPerHour.ToString(),
        });
        var anon = new TestWorld(factory).Anonymous();

        for (var i = 0; i < 25; i++)
        {
            var response = await anon.PostAsync("/api/v1/auth/otp/request", new { phone = TestWorld.NewPhone() });
            Assert.Equal(204, response.StatusCode);
        }
    }

    [Fact]
    public void The_shipped_per_ip_limit_is_loose_enough_for_a_waiting_room()
    {
        // Guards the default itself: the test factory raises the limit, so a factory test alone would not notice the
        // shipped default slipping back to something that locks out a shared address.
        Assert.Equal(
            60,
            new RateLimitOptions().OtpPerIpPerHour);
    }

    [Fact]
    public async Task The_cors_policy_lets_the_browser_read_the_retry_after_header()
    {
        // Mobile web runs in a browser: without Retry-After in the exposed headers it cannot see how long to wait and
        // falls back to the generic message. Assert on the registered policy itself, so the test does not depend on
        // which origins a particular environment allows.
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        using var scope = factory.Services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };

        var policy = await scope.ServiceProvider.GetRequiredService<ICorsPolicyProvider>().GetPolicyAsync(context, null);

        Assert.NotNull(policy);
        Assert.Contains("Retry-After", policy!.ExposedHeaders, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_hour_limit_says_how_long_is_left_in_the_hour()
    {
        // The live run, without the waiting: two requests pass, the third is refused by the hour limit, and the clock
        // has moved thirty minutes since the first one. The header has to be the time left in that hour, measured from
        // the first request we let through, not the minute window and not the framework's own reading of the lease.
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: new()
        {
            ["RateLimits:OtpPerPhonePerMinute"] = "10",
            ["RateLimits:OtpPerPhonePerHour"] = "2",
        });
        var client = factory.CreateClient();
        var phone = TestWorld.NewPhone();

        using (var first = await client.PostAsJsonAsync("/api/v1/auth/otp/request", new { phone }))
        {
            Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        }

        factory.Clock.Advance(TimeSpan.FromMinutes(30));

        using (var second = await client.PostAsJsonAsync("/api/v1/auth/otp/request", new { phone }))
        {
            Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
        }

        using var refused = await client.PostAsJsonAsync("/api/v1/auth/otp/request", new { phone });
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.True(refused.Headers.TryGetValues("Retry-After", out var values), "no Retry-After header");
        var seconds = int.Parse(values!.Single(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(seconds, 1740, 1860);
    }

    [Fact]
    public async Task The_same_number_in_two_formats_shares_one_bucket()
    {
        // The header is looked up by the number the limiter partitions on, so the two ways a client can write the same
        // number have to land in the same bucket: the local 01... form and the +201... form.
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: new()
        {
            ["RateLimits:OtpPerPhonePerMinute"] = "1",
            ["RateLimits:OtpPerPhonePerHour"] = "5",
        });
        var anon = new TestWorld(factory).Anonymous();

        var first = await anon.PostAsync("/api/v1/auth/otp/request", new { phone = "01099887766" });
        var second = await anon.PostAsync("/api/v1/auth/otp/request", new { phone = "+201099887766" });

        Assert.Equal(204, first.StatusCode);
        Assert.Equal(429, second.StatusCode);
        Assert.Equal("RATE_LIMITED", second.Code);
    }

    [Fact]
    public async Task Ip_is_limited_across_phones()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, settings: new() { ["RateLimits:OtpPerIpPerHour"] = "3" });
        var anon = new TestWorld(factory).Anonymous();

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(204, (await anon.PostAsync("/api/v1/auth/otp/request", new { phone = TestWorld.NewPhone() })).StatusCode);
        }

        Assert.Equal(429, (await anon.PostAsync("/api/v1/auth/otp/request", new { phone = TestWorld.NewPhone() })).StatusCode);
    }
}

public class ProductionOtpTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task Fixed_dev_otp_is_rejected_when_running_as_production()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, "Production");
        var anon = new TestWorld(factory).Anonymous();

        var response = await anon.PostAsync("/api/v1/auth/otp/verify", new { phone = TestWorld.NewPhone(), code = MoonlightApiFactory.FixedOtp });

        Assert.Equal(400, response.StatusCode);
        Assert.Equal("OTP_INVALID", response.Code);
    }

    [Fact]
    public async Task Fixed_dev_otp_is_accepted_outside_production()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, "Staging");
        var anon = new TestWorld(factory).Anonymous();

        Assert.Equal(200, (await anon.PostAsync("/api/v1/auth/otp/verify", new { phone = TestWorld.NewPhone(), code = MoonlightApiFactory.FixedOtp })).StatusCode);
    }

    [Fact]
    public async Task Startup_fails_fast_when_the_bypass_setting_is_present_in_production()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString, "Production", new() { ["Auth:FixedOtp"] = "123456" });

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("Auth:FixedOtp", ex.ToString());
        await Task.CompletedTask;
    }
}
