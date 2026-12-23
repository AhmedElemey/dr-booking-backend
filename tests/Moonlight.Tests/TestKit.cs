using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Common;
using Moonlight.Api.Console.Auth;
using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Tests;

public sealed class Resp(HttpStatusCode status, JsonElement body)
{
    public HttpStatusCode Status { get; } = status;

    public JsonElement Body { get; } = body;

    public int StatusCode => (int)Status;

    public string? Code => Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty("code", out var c) ? c.GetString() : null;

    public JsonElement this[string name] => Body.GetProperty(name);

    public Guid Id => Body.GetProperty("id").GetGuid();
}

// A client (anonymous or logged in) with JSON helpers.
public sealed class Session(HttpClient client, User? user = null, string? accessToken = null, string? refreshToken = null)
{
    public HttpClient Client { get; } = client;

    public User? User { get; } = user;

    public string? AccessToken { get; } = accessToken;

    public string? RefreshToken { get; } = refreshToken;

    public Task<Resp> GetAsync(string url, string? language = null) => SendAsync(HttpMethod.Get, url, null, language);

    public Task<Resp> PostAsync(string url, object? body = null) => SendAsync(HttpMethod.Post, url, body ?? new { });

    public Task<Resp> PutAsync(string url, object? body) => SendAsync(HttpMethod.Put, url, body);

    public Task<Resp> PatchAsync(string url, object? body) => SendAsync(HttpMethod.Patch, url, body);

    public Task<Resp> DeleteAsync(string url) => SendAsync(HttpMethod.Delete, url, null);

    public async Task<Resp> SendAsync(HttpMethod method, string url, object? body, string? language = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (language is not null)
        {
            request.Headers.AcceptLanguage.ParseAdd(language);
        }

        using var response = await Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        // An image or a file has no JSON body: the call still has a status and a content type, which is what those
        // routes are tested for (the QR endpoints answer image/png and image/svg+xml).
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var isJson = mediaType is null or "application/json" or "application/problem+json" or "text/json";
        var json = isJson && !string.IsNullOrWhiteSpace(text)
            ? JsonDocument.Parse(text).RootElement.Clone()
            : default;
        return new Resp(response.StatusCode, json);
    }
}

// Test data helpers working directly against the database of one factory.
public sealed class TestWorld(MoonlightApiFactory factory)
{
    private static int _counter = 10_000_000;

    public MoonlightApiFactory Factory { get; } = factory;

    public static string NewPhone() => "+2010" + Interlocked.Increment(ref _counter);

    public Session Anonymous() => new(Factory.CreateClient());

    public async Task<T> WithDbAsync<T>(Func<MoonlightDbContext, Task<T>> action)
    {
        using var scope = Factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<MoonlightDbContext>());
    }

    public async Task<Session> LoginAsync(string phone)
    {
        var role = await WithDbAsync(async db => (await db.Users.FirstOrDefaultAsync(u => u.Phone == phone))?.Role);
        if (role == UserRole.PlatformAdmin)
        {
            // A platform admin has no clinic-token door at all: it signs in through the console, phone code then
            // authenticator, and its token is a console session.
            return await ConsoleSessionAsync(phone);
        }

        var client = Factory.CreateClient();
        var anonymous = new Session(client);
        var code = MoonlightApiFactory.FixedOtp;

        var response = await anonymous.PostAsync("/api/v1/auth/otp/verify", new { phone, code });
        Assert.Equal(200, response.StatusCode);
        var token = response["accessToken"].GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var user = await WithDbAsync(db => db.Users.FindAsync(response["user"].GetProperty("id").GetGuid()).AsTask());
        return new Session(client, user, token, response["refreshToken"].GetString());
    }

    public async Task<Session> LoginAsync(User user) => await LoginAsync(user.Phone);

    /// <summary>The console's first step is an email and a password, then the authenticator. Test accounts get one of each.</summary>
    public const string ConsolePassword = "console-test-password";

    public static string ConsoleEmail(string phone) => phone.TrimStart('+') + "@console.test";

    /// <summary>
    /// The console sign-in, end to end: the account is given an authenticator, the phone code asks for a challenge, the
    /// authenticator code answers it, and the session token it returns is the one the platform routes accept.
    /// </summary>
    public async Task<Session> ConsoleSessionAsync(string phone)
    {
        var protector = Factory.Services.GetRequiredService<ConsoleSecretProtector>();
        var secret = Totp.NewSecret();
        var email = ConsoleEmail(phone);
        await WithDbAsync(async db =>
        {
            var user = await db.Users.FirstAsync(u => u.Phone == phone);
            user.Email = email;
            user.PasswordHash = PasswordHash.Create(ConsolePassword);
            user.PasswordFailedAttempts = 0;
            user.PasswordLockedUntil = null;
            user.TotpSecret = protector.Protect(secret);
            user.TotpEnabledAt ??= Factory.Clock.UtcNow;
            user.TotpFailedAttempts = 0;
            user.TotpLockedUntil = null;
            user.TotpLastStep = null;
            await db.SaveChangesAsync();
            return 0;
        });

        var client = Factory.CreateClient();
        var anonymous = new Session(client);
        var challenge = await anonymous.PostAsync("/api/v1/console/session", new { email, password = ConsolePassword });
        Assert.Equal(200, challenge.StatusCode);
        var challengeToken = challenge["challengeToken"].GetString()!;

        var totp = Totp.Code(Totp.Base32Decode(secret), Factory.Clock.GetUtcNow());
        var session = await anonymous.PostAsync("/api/v1/console/session/totp", new { challengeToken, code = totp });
        Assert.Equal(200, session.StatusCode);
        var token = session["token"].GetString()!;

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var user = await WithDbAsync(db => db.Users.FirstAsync(u => u.Phone == phone));
        return new Session(client, user, token);
    }

    private string? LastRecordedCode(string phone)
    {
        var message = Factory.Sms.Sent.LastOrDefault(s => s.Phone == phone).Message;
        var match = System.Text.RegularExpressions.Regex.Match(message ?? "", @"\d{6}");
        return match.Success ? match.Value : null;
    }

    // Sign-in creates the account with a phone and no name, and a booking needs one. A test patient is given the name the
    // app asks for, so tests about booking are about booking; the one test that wants a nameless account removes it.
    public async Task<Session> NewPatientAsync()
    {
        var patient = await LoginAsync(NewPhone());
        await WithDbAsync(async db =>
        {
            var user = await db.Users.FirstAsync(u => u.Id == patient.User!.Id);
            user.FullName = "مريض اختبار";
            await db.SaveChangesAsync();
            return 0;
        });
        return patient;
    }

    public Task<Clinic> NewClinicAsync(string name = "Clinic", bool active = true, string city = "Cairo") =>
        WithDbAsync(async db =>
        {
            var clinic = new Clinic
            {
                NameAr = name + " ar",
                NameEn = name,
                Slug = Moonlight.Api.Common.Slug.From(name + "-" + Guid.NewGuid().ToString("N")[..6], "clinic"),
                Region = Moonlight.Api.Infrastructure.ReferenceData.RegionOf(city),
                AddressAr = "عنوان",
                AddressEn = "Address",
                City = city,
                Phone = "+20221234567",
                IsActive = active,
                CreatedAt = Factory.Clock.UtcNow,
            };
            db.Clinics.Add(clinic);
            await db.SaveChangesAsync();
            // A clinic written straight to the database is only seen by the feature cache after a refresh (the host does one each minute).
            await Factory.Services.GetRequiredService<Moonlight.Api.Features.Flags.ClinicFeatureOverrides>().RefreshAsync();
            return clinic;
        });

    public Task<Doctor> NewDoctorAsync(Clinic clinic, string name = "Dr Test", bool published = true, Guid? specialtyId = null) =>
        WithDbAsync(async db =>
        {
            var user = new User { Phone = NewPhone(), FullName = name, Role = UserRole.Doctor, CreatedAt = Factory.Clock.UtcNow };
            var doctor = new Doctor
            {
                UserId = user.Id,
                ClinicId = clinic.Id,
                SpecialtyId = specialtyId ?? ReferenceData.GeneralDentistryId,
                Slug = Slug(name),
                NameEn = name,
                NameAr = name + " ar",
                IsPublished = published,
                CreatedAt = Factory.Clock.UtcNow,
            };
            db.Users.Add(user);
            db.Doctors.Add(doctor);
            db.Memberships.Add(new Membership { UserId = user.Id, ClinicId = clinic.Id, Role = UserRole.Doctor, CreatedAt = Factory.Clock.UtcNow });
            await db.SaveChangesAsync();
            return doctor;
        });

    public Task<User> NewStaffAsync(Clinic clinic, bool isAdmin = false) =>
        WithDbAsync(async db =>
        {
            var user = new User { Phone = NewPhone(), FullName = "Staff", Role = UserRole.ClinicStaff, CreatedAt = Factory.Clock.UtcNow };
            db.Users.Add(user);
            db.ClinicStaff.Add(new ClinicStaff { UserId = user.Id, ClinicId = clinic.Id, IsAdmin = isAdmin });
            db.Memberships.Add(new Membership { UserId = user.Id, ClinicId = clinic.Id, Role = UserRole.ClinicStaff, IsClinicAdmin = isAdmin, CreatedAt = Factory.Clock.UtcNow });
            await db.SaveChangesAsync();
            return user;
        });

    public Task<User> NewAdminAsync() =>
        WithDbAsync(async db =>
        {
            var user = new User { Phone = NewPhone(), FullName = "Admin", Role = UserRole.PlatformAdmin, CreatedAt = Factory.Clock.UtcNow };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            return user;
        });

    public Task<Slot> NewSlotAsync(Doctor doctor, TimeSpan fromNow, int minutes = 30, SlotStatus status = SlotStatus.Open) =>
        NewSlotAtAsync(doctor, Factory.Clock.SlotStart(fromNow), minutes, status);

    public Task<Slot> NewSlotAtAsync(Doctor doctor, DateTime startsAt, int minutes = 30, SlotStatus status = SlotStatus.Open) =>
        WithDbAsync(async db =>
        {
            var slot = new Slot
            {
                DoctorId = doctor.Id,
                ClinicId = doctor.ClinicId,
                StartsAt = startsAt,
                EndsAt = startsAt.AddMinutes(minutes),
                Status = status,
                CreatedAt = Factory.Clock.UtcNow,
            };
            db.Slots.Add(slot);
            await db.SaveChangesAsync();
            return slot;
        });

    public Task<Service> NewServiceAsync(Doctor doctor, bool active = true) =>
        WithDbAsync(async db =>
        {
            var service = new Service { ClinicId = doctor.ClinicId, DoctorId = doctor.Id, NameAr = "كشف", NameEn = "Check-up", DurationMinutes = 30, PriceEgp = 300, IsActive = active };
            db.Services.Add(service);
            await db.SaveChangesAsync();
            return service;
        });

    public Task<List<Appointment>> AppointmentsOfSlotAsync(Guid slotId) =>
        WithDbAsync(db => Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(db.Appointments.Where(a => a.SlotId == slotId)));

    public Task<SlotStatus> SlotStatusAsync(Guid slotId) =>
        WithDbAsync(db => Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstAsync(db.Slots.Where(s => s.Id == slotId).Select(s => s.Status)));

    // Books through the patient API and returns the appointment id.
    public async Task<Guid> BookAsync(Session patient, Slot slot)
    {
        var response = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id });
        Assert.Equal(201, response.StatusCode);
        return response.Id;
    }

    private static string Slug(string name) => name.ToLowerInvariant().Replace(' ', '-') + "-" + Guid.NewGuid().ToString("N")[..6];
}
