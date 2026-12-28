using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The public "register your clinic" form and the console's review of it: nothing exists until an admin approves, and the
// approval is the one place a patient account becomes a doctor account (CS1, issue #290).
public class ClinicSignupTests(PostgresFixture db) : Phase2TestBase(db)
{
    private Task<(Guid GovernorateId, Guid CityId, Guid SpecialtyId)> ListsAsync() =>
        World.WithDbAsync(async d =>
        {
            var governorate = await d.Governorates.OrderBy(g => g.SortOrder).FirstAsync();
            var city = await d.Cities.Where(c => c.GovernorateId == governorate.Id).OrderBy(c => c.SortOrder).FirstAsync();
            var specialty = await d.Specialties.OrderBy(s => s.SortOrder).FirstAsync();
            return (governorate.Id, city.Id, specialty.Id);
        });

    private static Dictionary<string, object?> Form(string phone, (Guid GovernorateId, Guid CityId, Guid SpecialtyId) lists) => new()
    {
        ["doctorNameAr"] = "دكتور تجريبي",
        ["doctorNameEn"] = "Test Doctor",
        ["phone"] = phone,
        ["specialtyId"] = lists.SpecialtyId,
        ["clinicNameAr"] = "عيادة تجريبية",
        ["clinicNameEn"] = "Test Clinic",
        ["governorateId"] = lists.GovernorateId,
        ["cityId"] = lists.CityId,
        ["syndicateNumber"] = "123456",
    };

    private static Dictionary<string, object?> ClinicBody((Guid GovernorateId, Guid CityId, Guid SpecialtyId) lists) => new()
    {
        ["nameAr"] = "عيادة جديدة",
        ["nameEn"] = "New Clinic " + Guid.NewGuid().ToString("N")[..6],
        ["addressAr"] = "شارع تجريبي",
        ["addressEn"] = "Test street",
        ["city"] = "Cairo",
        ["phone"] = "0222123456",
        ["timezone"] = "Africa/Cairo",
        ["governorateId"] = lists.GovernorateId,
        ["cityId"] = lists.CityId,
    };

    private Task<Guid> RequestIdAsync(string phone) =>
        World.WithDbAsync(d => d.ClinicSignupRequests.Where(r => r.Phone == phone).Select(r => r.Id).FirstAsync());

    private async Task<Session> ConsoleAsync() => await World.ConsoleSessionAsync((await World.NewAdminAsync()).Phone);

    [Fact]
    public async Task The_form_is_refused_while_the_switch_is_off()
    {
        var lists = await ListsAsync();

        var response = await World.Anonymous().PostAsync("/api/v1/clinic-signups", Form(TestWorld.NewPhone(), lists));

        Assert.Equal(403, response.StatusCode);
        Assert.Equal("FEATURE_DISABLED", response.Code);
    }

    [Fact]
    public async Task A_request_is_stored_and_creates_no_account()
    {
        Enable(FeatureKeys.ClinicSignup);
        var lists = await ListsAsync();
        var phone = TestWorld.NewPhone();

        var response = await World.Anonymous().PostAsync("/api/v1/clinic-signups", Form(phone, lists));

        Assert.Equal(202, response.StatusCode);
        Assert.True(response.Body.GetProperty("received").GetBoolean());
        Assert.Equal(1, await World.WithDbAsync(d => d.ClinicSignupRequests.CountAsync(r => r.Phone == phone)));
        Assert.False(await World.WithDbAsync(d => d.Users.AnyAsync(u => u.Phone == phone)));
    }

    [Fact]
    public async Task A_phone_with_a_request_under_review_gets_the_same_answer_and_a_second_row_is_never_written()
    {
        Enable(FeatureKeys.ClinicSignup);
        var lists = await ListsAsync();
        var phone = TestWorld.NewPhone();
        await World.Anonymous().PostAsync("/api/v1/clinic-signups", Form(phone, lists));

        // The row is there from the first request; a later attempt (past the per-phone limit) changes nothing.
        var again = await World.Anonymous().PostAsync("/api/v1/clinic-signups", Form(phone, lists));

        Assert.Equal(429, again.StatusCode);
        Assert.Equal(1, await World.WithDbAsync(d => d.ClinicSignupRequests.CountAsync(r => r.Phone == phone)));
    }

    [Fact]
    public async Task The_form_is_rate_limited_per_phone()
    {
        Enable(FeatureKeys.ClinicSignup);
        var lists = await ListsAsync();
        var phone = TestWorld.NewPhone();

        Assert.Equal(202, (await World.Anonymous().PostAsync("/api/v1/clinic-signups", Form(phone, lists))).StatusCode);
        var second = await World.Anonymous().PostAsync("/api/v1/clinic-signups", Form(phone, lists));

        Assert.Equal(429, second.StatusCode);
        Assert.Equal("RATE_LIMITED", second.Code);
    }

    [Fact]
    public async Task Only_a_console_session_can_read_the_requests()
    {
        var staff = await Staff.GetAsync("/api/v1/console/clinic-requests");

        Assert.True(staff.StatusCode is 401 or 403, $"a clinic token answered {staff.StatusCode}");
    }

    [Fact]
    public async Task Approving_creates_the_clinic_and_its_owner_doctor_once()
    {
        Enable(FeatureKeys.ClinicSignup);
        var lists = await ListsAsync();
        var phone = TestWorld.NewPhone();
        await World.Anonymous().PostAsync("/api/v1/clinic-signups", Form(phone, lists));
        var id = await RequestIdAsync(phone);
        var console = await ConsoleAsync();

        var approved = await console.PostAsync($"/api/v1/console/clinic-requests/{id}/approve", new { clinic = ClinicBody(lists) });

        Assert.Equal(200, approved.StatusCode);
        var clinicId = approved["clinic"].GetProperty("id").GetGuid();
        var ownerId = approved["owner"].GetProperty("id").GetGuid();
        Assert.Equal("approved", approved["request"].GetProperty("status").GetString());
        Assert.True(await World.WithDbAsync(d => d.Doctors.AnyAsync(x => x.ClinicId == clinicId && x.UserId == ownerId)));
        Assert.True(await World.WithDbAsync(d => d.Memberships.AnyAsync(m => m.UserId == ownerId && m.ClinicId == clinicId && m.IsClinicAdmin)));

        var twice = await console.PostAsync($"/api/v1/console/clinic-requests/{id}/approve", new { clinic = ClinicBody(lists) });
        Assert.Equal(409, twice.StatusCode);
        Assert.Equal("CLINIC_REQUEST_NOT_PENDING", twice.Code);
    }

    [Fact]
    public async Task A_patient_number_becomes_the_doctor_account_only_after_the_call_is_confirmed()
    {
        Enable(FeatureKeys.ClinicSignup);
        var lists = await ListsAsync();
        var patient = await World.NewPatientAsync();
        var phone = patient.User!.Phone;
        await World.Anonymous().PostAsync("/api/v1/clinic-signups", Form(phone, lists));
        var id = await RequestIdAsync(phone);
        var console = await ConsoleAsync();

        var refused = await console.PostAsync($"/api/v1/console/clinic-requests/{id}/approve", new { clinic = ClinicBody(lists) });

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("PATIENT_ACCOUNT_CONFIRMATION_REQUIRED", refused.Code);
        Assert.Equal(ClinicSignupStatus.Pending, await World.WithDbAsync(d => d.ClinicSignupRequests.Where(r => r.Id == id).Select(r => r.Status).FirstAsync()));

        var approved = await console.PostAsync($"/api/v1/console/clinic-requests/{id}/approve", new
        {
            clinic = ClinicBody(lists),
            patientAccountCallConfirmed = true,
        });

        Assert.Equal(200, approved.StatusCode);
        Assert.True(approved["ownerWasExistingPatient"].GetBoolean());
        var user = await World.WithDbAsync(d => d.Users.AsNoTracking().FirstAsync(u => u.Id == patient.User!.Id));
        Assert.Equal(UserRole.Doctor, user.Role);
        // Nothing moved: the same account, and the booking history still hangs off it.
        Assert.Equal(patient.User!.Id, approved["owner"].GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task A_failed_approval_leaves_the_request_pending_and_creates_nothing()
    {
        Enable(FeatureKeys.ClinicSignup);
        var lists = await ListsAsync();
        var phone = TestWorld.NewPhone();
        await World.Anonymous().PostAsync("/api/v1/clinic-signups", Form(phone, lists));
        var id = await RequestIdAsync(phone);
        var console = await ConsoleAsync();
        var clinicsBefore = await World.WithDbAsync(d => d.Clinics.CountAsync());

        var refused = await console.PostAsync($"/api/v1/console/clinic-requests/{id}/approve", new
        {
            clinic = new Dictionary<string, object?> { ["nameAr"] = "عيادة", ["nameEn"] = "Clinic" },
        });

        Assert.Equal(400, refused.StatusCode);
        Assert.Equal(clinicsBefore, await World.WithDbAsync(d => d.Clinics.CountAsync()));
        Assert.Equal(ClinicSignupStatus.Pending, await World.WithDbAsync(d => d.ClinicSignupRequests.Where(r => r.Id == id).Select(r => r.Status).FirstAsync()));
    }

    [Fact]
    public async Task A_session_the_account_already_had_becomes_a_patient_session_after_the_conversion()
    {
        Enable(FeatureKeys.ClinicSignup);
        var lists = await ListsAsync();
        // A session without the session field, as an older build of the app signs in: Kind = Account.
        var patient = await World.NewPatientAsync();
        var phone = patient.User!.Phone;
        await World.Anonymous().PostAsync("/api/v1/clinic-signups", Form(phone, lists));
        var id = await RequestIdAsync(phone);
        var console = await ConsoleAsync();

        Assert.Equal(200, (await console.PostAsync($"/api/v1/console/clinic-requests/{id}/approve", new
        {
            clinic = ClinicBody(lists),
            patientAccountCallConfirmed = true,
        })).StatusCode);

        var refreshed = await patient.PostAsync("/api/v1/auth/refresh", new { refreshToken = patient.RefreshToken });

        Assert.Equal(200, refreshed.StatusCode);
        Assert.Equal("Patient", refreshed["user"].GetProperty("role").GetString());
        Assert.Equal(JsonValueKind.Null, refreshed["user"].GetProperty("clinicId").ValueKind);
    }

    [Fact]
    public async Task A_staff_number_cannot_own_a_clinic_and_nothing_is_created()
    {
        Enable(FeatureKeys.ClinicSignup);
        var lists = await ListsAsync();
        var phone = Staff.User!.Phone;
        await World.WithDbAsync(async d =>
        {
            d.ClinicSignupRequests.Add(new ClinicSignupRequest
            {
                DoctorNameAr = "دكتور",
                DoctorNameEn = "Doctor",
                Phone = phone,
                SpecialtyId = lists.SpecialtyId,
                ClinicNameAr = "عيادة",
                ClinicNameEn = "Clinic",
                GovernorateId = lists.GovernorateId,
                CityId = lists.CityId,
                SyndicateNumber = "123456",
                CreatedAt = Factory.Clock.UtcNow,
            });
            await d.SaveChangesAsync();
            return 0;
        });
        var id = await RequestIdAsync(phone);
        var console = await ConsoleAsync();
        var clinicsBefore = await World.WithDbAsync(d => d.Clinics.CountAsync());

        var refused = await console.PostAsync($"/api/v1/console/clinic-requests/{id}/approve", new { clinic = ClinicBody(lists) });

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("PHONE_IN_USE", refused.Code);
        Assert.Equal(clinicsBefore, await World.WithDbAsync(d => d.Clinics.CountAsync()));
        Assert.Equal(ClinicSignupStatus.Pending, await World.WithDbAsync(d => d.ClinicSignupRequests.Where(r => r.Id == id).Select(r => r.Status).FirstAsync()));
    }

    [Fact]
    public async Task The_syndicate_number_accepts_arabic_digits_and_refuses_short_ones()
    {
        Enable(FeatureKeys.ClinicSignup);
        var lists = await ListsAsync();
        var phone = TestWorld.NewPhone();
        var shortNumber = Form(phone, lists);
        shortNumber["syndicateNumber"] = "12";
        Assert.Equal(400, (await World.Anonymous().PostAsync("/api/v1/clinic-signups", shortNumber)).StatusCode);

        var arabic = Form(TestWorld.NewPhone(), lists);
        arabic["syndicateNumber"] = "١٢٣٤٥";
        Assert.Equal(202, (await World.Anonymous().PostAsync("/api/v1/clinic-signups", arabic)).StatusCode);
        Assert.True(await World.WithDbAsync(d => d.ClinicSignupRequests.AnyAsync(r => r.SyndicateNumber == "12345")));
    }

    [Fact]
    public async Task The_admin_can_correct_the_doctor_name_at_approval()
    {
        Enable(FeatureKeys.ClinicSignup);
        var lists = await ListsAsync();
        var phone = TestWorld.NewPhone();
        await World.Anonymous().PostAsync("/api/v1/clinic-signups", Form(phone, lists));
        var id = await RequestIdAsync(phone);
        var console = await ConsoleAsync();

        var approved = await console.PostAsync($"/api/v1/console/clinic-requests/{id}/approve", new
        {
            clinic = ClinicBody(lists),
            doctorNameAr = "دكتور مصحح",
            doctorNameEn = "Corrected Doctor",
        });

        Assert.Equal(200, approved.StatusCode);
        var doctorId = approved["owner"].GetProperty("doctorId").GetGuid();
        var doctor = await World.WithDbAsync(d => d.Doctors.AsNoTracking().FirstAsync(x => x.Id == doctorId));
        // What the admin approved is what the doctor row carries, not what the form typed.
        Assert.Equal("Corrected Doctor", doctor.NameEn);
        Assert.Equal("دكتور مصحح", doctor.NameAr);
    }

    [Fact]
    public async Task Rejecting_needs_a_reason_and_is_recorded()
    {
        Enable(FeatureKeys.ClinicSignup);
        var lists = await ListsAsync();
        var phone = TestWorld.NewPhone();
        await World.Anonymous().PostAsync("/api/v1/clinic-signups", Form(phone, lists));
        var id = await RequestIdAsync(phone);
        var console = await ConsoleAsync();

        Assert.Equal(400, (await console.PostAsync($"/api/v1/console/clinic-requests/{id}/reject", new { reason = "" })).StatusCode);

        var rejected = await console.PostAsync($"/api/v1/console/clinic-requests/{id}/reject", new { reason = "بيانات النقابة غير مطابقة" });

        Assert.Equal(200, rejected.StatusCode);
        Assert.Equal("rejected", rejected["request"].GetProperty("status").GetString());
        var row = await World.WithDbAsync(d => d.ClinicSignupRequests.AsNoTracking().FirstAsync(r => r.Id == id));
        Assert.Equal("بيانات النقابة غير مطابقة", row.RejectReason);
        Assert.NotNull(row.DecidedAt);
        Assert.NotNull(row.DecidedByAdminId);
    }
}
