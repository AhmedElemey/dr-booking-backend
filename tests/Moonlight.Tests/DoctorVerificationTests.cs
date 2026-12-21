using System.Net.Http.Headers;
using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Doctor verification (Ahmed, Dec 21, 2026): the doctor or the clinic admin sends the syndicate number and a photo of the
// card, the console approves or refuses it with a reason, and the badge shows on the site while the doctor's name, number
// and card stay as they were approved. Verification belongs to the person, so one approval covers every clinic he works
// in, and reception, which works the diary, is refused.
public class DoctorVerificationTests(PostgresFixture db) : Phase2TestBase(db)
{
    // The console's sign-in is a platform-wide door, so this class keeps its own database.
    protected override bool IsolatedDatabase => true;

    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private string Papers(Guid doctorId) => $"/api/v1/dashboard/doctors/{doctorId}/verification";

    private async Task<Session> ConsoleAsync() => await World.LoginAsync(await World.NewAdminAsync());

    private static async Task<Resp> SubmitAsync(
        Session session,
        string url,
        string? number = "12345",
        byte[]? bytes = null,
        string fileName = "card.png")
    {
        using var form = new MultipartFormDataContent();
        if (number is not null)
        {
            form.Add(new StringContent(number), "syndicateNumber");
        }

        var part = new ByteArrayContent(bytes ?? Png);
        part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(part, "file", fileName);
        using var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = form };
        using var response = await session.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var json = string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone();
        return new Resp(response.StatusCode, json);
    }

    // The doctor's public page carries the badge, which is the thing a patient sees.
    private async Task<bool> PublicBadgeAsync(Doctor doctor)
    {
        var profile = await World.Anonymous().GetAsync($"/api/v1/doctors/{doctor.Slug}", "en");
        Assert.Equal(200, profile.StatusCode);
        return profile["verified"].GetBoolean();
    }

    private async Task<Session> ConsoleWithPapersAsync(Guid doctorId, string number = "12345")
    {
        var console = await ConsoleAsync();
        var submitted = await SubmitAsync(ClinicAdmin, Papers(doctorId), number);
        Assert.Equal(200, submitted.StatusCode);
        return console;
    }

    private async Task<Guid> PendingIdAsync(Session console, Guid doctorId) =>
        (await console.GetAsync("/api/v1/console/doctor-verifications?status=pending")).Body
            .GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("doctorId").GetGuid() == doctorId)
            .GetProperty("id").GetGuid();

    [Fact]
    public async Task Reception_neither_reads_nor_sends_a_doctor_papers()
    {
        Enable(FeatureKeys.DoctorVerification);

        Assert.Equal(403, (await Staff.GetAsync(Papers(Doctor.Id))).StatusCode);
        Assert.Equal(403, (await SubmitAsync(Staff, Papers(Doctor.Id))).StatusCode);

        // Nothing was written by the refused call.
        var rows = await World.WithDbAsync(d => d.DoctorVerificationRequests.AsNoTracking().IgnoreQueryFilters().CountAsync());
        Assert.Equal(0, rows);
    }

    [Fact]
    public async Task The_doctor_sends_his_own_papers_and_the_admin_sends_any_doctors()
    {
        Enable(FeatureKeys.DoctorVerification);

        var mine = await SubmitAsync(DoctorSession, Papers(Doctor.Id), "12345");
        Assert.Equal(200, mine.StatusCode);
        Assert.Equal("pending", mine["status"].GetString());
        Assert.Equal("12345", mine["syndicateNumber"].GetString());
        Assert.False(mine["verified"].GetBoolean());

        // One pending submission per person: a second one waits for the console's decision.
        var again = await SubmitAsync(DoctorSession, Papers(Doctor.Id), "12345");
        Assert.Equal(409, again.StatusCode);
        Assert.Equal("DOCTOR_VERIFICATION_PENDING", again.Code);

        // The clinic admin sends for another doctor on his team.
        var other = await World.NewDoctorAsync(Clinic, "Dr Second");
        var byAdmin = await SubmitAsync(ClinicAdmin, Papers(other.Id), "67890");
        Assert.Equal(200, byAdmin.StatusCode);
        Assert.Equal("pending", byAdmin["status"].GetString());

        // The submission and its number are in the clinic's audit log.
        var audit = await World.WithDbAsync(d => d.ClinicAuditLog.AsNoTracking()
            .Where(a => a.ClinicId == Clinic.Id && a.Entity == "doctorVerification" && a.EntityId == Doctor.Id)
            .ToListAsync());
        var entry = Assert.Single(audit);
        Assert.Equal("doctor.verification.submitted", entry.Action);
        Assert.Contains("12345", entry.AfterJson!);
    }

    [Fact]
    public async Task An_empty_number_or_a_file_that_is_not_an_image_is_refused()
    {
        Enable(FeatureKeys.DoctorVerification);

        Assert.Equal(400, (await SubmitAsync(DoctorSession, Papers(Doctor.Id), "   ")).StatusCode);
        Assert.Equal(400, (await SubmitAsync(DoctorSession, Papers(Doctor.Id), new string('9', 31))).StatusCode);
        var notAnImage = await SubmitAsync(DoctorSession, Papers(Doctor.Id), bytes: "%PDF-1.4\n"u8.ToArray(), fileName: "card.pdf");
        Assert.Equal(400, notAnImage.StatusCode);
        Assert.Equal("VALIDATION_FAILED", notAnImage.Code);
    }

    [Fact]
    public async Task Two_uploads_for_the_same_doctor_at_once_answer_409_not_500()
    {
        Enable(FeatureKeys.DoctorVerification);

        // Both requests can pass the "is anything pending" check before either row lands, so the database is what decides:
        // the one that loses has to read the same 409 as a doctor who sends his papers while the first is still waiting,
        // never a 500 (Ahmed, Dec 21, 2026).
        var results = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() => SubmitAsync(ClinicAdmin, Papers(Doctor.Id)))));

        Assert.Single(results.Where(r => r.StatusCode == 200));
        var refused = results.Where(r => r.StatusCode != 200).ToList();
        Assert.Equal(3, refused.Count);
        Assert.All(refused, r =>
        {
            Assert.Equal(409, r.StatusCode);
            Assert.Equal("DOCTOR_VERIFICATION_PENDING", r.Code);
        });

        // One submission stands, and it is the one that answered 200.
        var pending = await World.WithDbAsync(d => d.DoctorVerificationRequests.AsNoTracking()
            .CountAsync(r => r.DoctorUserId == Doctor.UserId && r.Status == DoctorVerificationStatus.Pending));
        Assert.Equal(1, pending);
    }

    [Fact]
    public async Task Another_clinics_doctor_is_a_404()
    {
        Enable(FeatureKeys.DoctorVerification);
        var otherClinic = await World.NewClinicAsync("Other Clinic");
        var stranger = await World.NewDoctorAsync(otherClinic, "Dr Stranger");

        Assert.Equal(404, (await ClinicAdmin.GetAsync(Papers(stranger.Id))).StatusCode);
        Assert.Equal(404, (await SubmitAsync(ClinicAdmin, Papers(stranger.Id))).StatusCode);
    }

    [Fact]
    public async Task Approval_puts_the_badge_on_the_public_page()
    {
        Enable(FeatureKeys.DoctorVerification);
        Assert.False(await PublicBadgeAsync(Doctor));

        var console = await ConsoleWithPapersAsync(Doctor.Id);
        var pending = await console.GetAsync("/api/v1/console/doctor-verifications?status=pending");
        Assert.Equal(200, pending.StatusCode);
        Assert.Equal(1, pending.Body.GetProperty("pendingCount").GetInt32());

        var approved = await console.PostAsync($"/api/v1/console/doctor-verifications/{await PendingIdAsync(console, Doctor.Id)}/approve");
        Assert.Equal(200, approved.StatusCode);
        Assert.Equal("approved", approved.Body.GetProperty("status").GetString());

        Assert.True(await PublicBadgeAsync(Doctor));
        var state = await DoctorSession.GetAsync(Papers(Doctor.Id));
        Assert.True(state["verified"].GetBoolean());
        Assert.False(state["needsReview"].GetBoolean());

        // A decision is made once.
        var again = await console.PostAsync($"/api/v1/console/doctor-verifications/{approved.Body.GetProperty("id").GetGuid()}/approve");
        Assert.Equal(409, again.StatusCode);
        Assert.Equal("DOCTOR_VERIFICATION_REVIEWED", again.Code);
    }

    [Fact]
    public async Task A_refusal_needs_a_reason_and_the_doctor_reads_it()
    {
        Enable(FeatureKeys.DoctorVerification);
        var console = await ConsoleWithPapersAsync(Doctor.Id);
        var id = await PendingIdAsync(console, Doctor.Id);

        Assert.Equal(400, (await console.PostAsync($"/api/v1/console/doctor-verifications/{id}/reject", new { reason = "  " })).StatusCode);

        var refused = await console.PostAsync($"/api/v1/console/doctor-verifications/{id}/reject", new { reason = "الصورة مش واضحة" });
        Assert.Equal(200, refused.StatusCode);
        Assert.Equal("rejected", refused.Body.GetProperty("status").GetString());

        var state = await DoctorSession.GetAsync(Papers(Doctor.Id));
        Assert.Equal("rejected", state["status"].GetString());
        Assert.Equal("الصورة مش واضحة", state["rejectReason"].GetString());
        Assert.False(state["verified"].GetBoolean());

        // He sends again straight away: a refusal never locks him out.
        Assert.Equal(200, (await SubmitAsync(DoctorSession, Papers(Doctor.Id))).StatusCode);
    }

    [Fact]
    public async Task The_badge_comes_from_the_last_approval_and_pending_or_refused_papers_keep_it()
    {
        Enable(FeatureKeys.DoctorVerification);
        var console = await ConsoleWithPapersAsync(Doctor.Id);
        await console.PostAsync($"/api/v1/console/doctor-verifications/{await PendingIdAsync(console, Doctor.Id)}/approve");
        Assert.True(await PublicBadgeAsync(Doctor));

        // The clinic renames the doctor: the approval no longer covers him, and the console lists him for review.
        var renamed = await ClinicAdmin.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", new
        {
            nameAr = "اسم جديد",
            nameEn = "New Name",
            specialtyId = Doctor.SpecialtyId,
        });
        Assert.Equal(200, renamed.StatusCode);
        Assert.False(await PublicBadgeAsync(Doctor));

        var review = await console.GetAsync("/api/v1/console/doctor-verifications?needsReview=true");
        Assert.Equal(200, review.StatusCode);
        Assert.Single(review.Body.GetProperty("items").EnumerateArray());

        // A new submission with the new name brings it back. The clock moves first so the two submissions do not tie.
        Factory.Clock.Advance(TimeSpan.FromMinutes(1));
        var resubmitted = await SubmitAsync(ClinicAdmin, Papers(Doctor.Id));
        Assert.Equal(200, resubmitted.StatusCode);
        await console.PostAsync($"/api/v1/console/doctor-verifications/{await PendingIdAsync(console, Doctor.Id)}/approve");
        Assert.True(await PublicBadgeAsync(Doctor));

        // A new number and a new card photo are papers waiting for the console, not a decision: the approval he already
        // has still covers him, so the badge stays until the console answers (Ahmed, Dec 21, 2026).
        Factory.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(200, (await SubmitAsync(ClinicAdmin, Papers(Doctor.Id), "99999")).StatusCode);
        Assert.True(await PublicBadgeAsync(Doctor));
        var afterNewNumber = await console.GetAsync("/api/v1/console/doctor-verifications?status=pending");
        var pendingRow = afterNewNumber.Body.GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("doctorId").GetGuid() == Doctor.Id);
        Assert.Equal("99999", pendingRow.GetProperty("syndicateNumber").GetString());

        // Refusing them does not take the badge away either: a refusal answers the request, not the approval that stands.
        var refused = await console.PostAsync(
            $"/api/v1/console/doctor-verifications/{pendingRow.GetProperty("id").GetGuid()}/reject",
            new { reason = "الصورة مش واضحة" });
        Assert.Equal(200, refused.StatusCode);
        Assert.True(await PublicBadgeAsync(Doctor));
    }

    [Fact]
    public async Task The_photo_the_bio_and_the_specialty_do_not_drop_the_badge()
    {
        Enable(FeatureKeys.DoctorVerification);
        var console = await ConsoleWithPapersAsync(Doctor.Id);
        await console.PostAsync($"/api/v1/console/doctor-verifications/{await PendingIdAsync(console, Doctor.Id)}/approve");
        Assert.True(await PublicBadgeAsync(Doctor));

        using var form = new MultipartFormDataContent();
        var photo = new ByteArrayContent(Png);
        photo.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(photo, "file", "photo.png");
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/dashboard/doctors/{Doctor.Id}/photo") { Content = form };
        using var uploaded = await ClinicAdmin.Client.SendAsync(request);
        Assert.Equal(200, (int)uploaded.StatusCode);

        var edited = await ClinicAdmin.PutAsync($"/api/v1/dashboard/doctors/{Doctor.Id}", new
        {
            nameAr = Doctor.NameAr,
            nameEn = Doctor.NameEn,
            specialtyId = Doctor.SpecialtyId,
            bioEn = "A new bio",
            consultationFeeEgp = 300,
        });
        Assert.Equal(200, edited.StatusCode);
        Assert.True(await PublicBadgeAsync(Doctor));
    }

    [Fact]
    public async Task The_switch_off_refuses_the_endpoints_and_hides_the_badge()
    {
        Enable(FeatureKeys.DoctorVerification);
        var console = await ConsoleWithPapersAsync(Doctor.Id);
        await console.PostAsync($"/api/v1/console/doctor-verifications/{await PendingIdAsync(console, Doctor.Id)}/approve");
        Assert.True(await PublicBadgeAsync(Doctor));

        Disable(FeatureKeys.DoctorVerification);
        Assert.False(await PublicBadgeAsync(Doctor));

        var refused = await DoctorSession.GetAsync(Papers(Doctor.Id));
        Assert.Equal(403, refused.StatusCode);
        Assert.Equal("FEATURE_DISABLED", refused.Code);
        Assert.Equal(403, (await SubmitAsync(ClinicAdmin, Papers(Doctor.Id))).StatusCode);
    }

    [Fact]
    public async Task The_card_is_only_readable_with_a_token_and_the_console_read_is_audited()
    {
        Enable(FeatureKeys.DoctorVerification);
        var console = await ConsoleWithPapersAsync(Doctor.Id);

        // No token, no card: there is no public path to it.
        Assert.Equal(401, (await World.Anonymous().GetAsync(Papers(Doctor.Id) + "/card")).StatusCode);

        // The card is an image, so it is read as bytes rather than through the JSON helper.
        using var mine = await DoctorSession.Client.GetAsync(Papers(Doctor.Id) + "/card");
        Assert.Equal(System.Net.HttpStatusCode.OK, mine.StatusCode);
        Assert.Equal("image/png", mine.Content.Headers.ContentType?.MediaType);
        Assert.NotEmpty(await mine.Content.ReadAsByteArrayAsync());

        var id = await PendingIdAsync(console, Doctor.Id);
        using var byConsole = await console.Client.GetAsync($"/api/v1/console/doctor-verifications/{id}/card");
        Assert.Equal(System.Net.HttpStatusCode.OK, byConsole.StatusCode);

        var audited = await World.WithDbAsync(d => d.ConsoleAuditEntries.AsNoTracking()
            .Where(a => a.Action == "verification.card.viewed" && a.ClinicId == Clinic.Id)
            .ToListAsync());
        Assert.NotEmpty(audited);

        // The clinic side is written down as well: whoever on the team opened the card is in the clinic's own log.
        var clinicSide = await World.WithDbAsync(d => d.ClinicAuditLog.AsNoTracking()
            .Where(a => a.Action == "verification.card.viewed" && a.Entity == "doctorVerification" && a.ClinicId == Clinic.Id)
            .ToListAsync());
        Assert.NotEmpty(clinicSide);
    }
}
