using System.Text.Json;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

public class RecordsTests(PostgresFixture db) : Phase2TestBase(db)
{
    private async Task<(Session Patient, Guid Id)> PatientWithVisitAsync()
    {
        var patient = await World.NewPatientAsync();
        await patient.PutAsync("/api/v1/me", new { fullName = "Hala Samir" });
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));
        return (patient, patient.User!.Id);
    }

    [Fact]
    public async Task Patient_list_detail_medical_info_and_entries()
    {
        Enable(FeatureKeys.PatientRecords);
        var (patient, userId) = await PatientWithVisitAsync();

        var list = await Staff.GetAsync("/api/v1/dashboard/patients?search=Hala");
        var row = Assert.Single(list.Body.EnumerateArray());
        Assert.Equal(userId, row.GetProperty("id").GetGuid());
        Assert.Equal(1, row.GetProperty("appointmentsCount").GetInt32());

        var info = await Staff.PutAsync($"/api/v1/dashboard/patients/{userId}/medical-info", new { bloodType = "O+", allergies = "Penicillin" });
        Assert.Equal(200, info.StatusCode);
        Assert.Equal(400, (await Staff.PutAsync($"/api/v1/dashboard/patients/{userId}/medical-info", new { bloodType = "Z" })).StatusCode);

        var hidden = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/records", new { kind = "Note", title = "Internal", body = "private" });
        var shown = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/records", new { kind = "Prescription", title = "Amoxicillin", visibleToPatient = true });
        Assert.Equal(201, hidden.StatusCode);
        Assert.Equal(201, shown.StatusCode);
        Assert.False(hidden["visibleToPatient"].GetBoolean());

        var detail = await Staff.GetAsync($"/api/v1/dashboard/patients/{userId}");
        Assert.Equal(2, detail["records"].GetArrayLength());
        Assert.Equal("O+", detail["medicalInfo"].GetProperty("bloodType").GetString());
        Assert.Equal(1, detail["appointments"].GetArrayLength());

        var mine = await patient.GetAsync("/api/v1/me/records");
        Assert.Equal("Amoxicillin", Assert.Single(mine["entries"].EnumerateArray()).GetProperty("title").GetString());
        Assert.Equal("Penicillin", mine["medicalInfo"].GetProperty("allergies").GetString());

        var updated = await DoctorSession.PutAsync($"/api/v1/dashboard/records/{hidden.Id}", new { kind = "Note", title = "Internal 2", visibleToPatient = true });
        Assert.Equal("Internal 2", updated["title"].GetString());
        Assert.Equal(2, (await patient.GetAsync("/api/v1/me/records"))["entries"].GetArrayLength());
        Assert.Equal(204, (await DoctorSession.DeleteAsync($"/api/v1/dashboard/records/{hidden.Id}")).StatusCode);
        Assert.Equal(1, (await patient.GetAsync("/api/v1/me/records"))["entries"].GetArrayLength());
    }

    // D-01: saving the medical info writes only what the body carries. An empty body used to answer 200 and store nulls.
    [Fact]
    public async Task Medical_info_saves_only_the_fields_the_body_carries()
    {
        Enable(FeatureKeys.PatientRecords);
        var (_, userId) = await PatientWithVisitAsync();
        var url = $"/api/v1/dashboard/patients/{userId}/medical-info";

        var first = await Staff.PutAsync(url, new { bloodType = "O+", allergies = "Penicillin", medications = "Metformin" });
        Assert.Equal(200, first.StatusCode);

        // A field the body leaves out keeps its stored value, and the one it carries is written.
        var partial = await Staff.PutAsync(url, new { chronicConditions = "Asthma" });
        Assert.Equal(200, partial.StatusCode);
        Assert.Equal("O+", partial["bloodType"].GetString());
        Assert.Equal("Penicillin", partial["allergies"].GetString());
        Assert.Equal("Metformin", partial["medications"].GetString());
        Assert.Equal("Asthma", partial["chronicConditions"].GetString());

        // An empty body is refused, and the row is left exactly as it was.
        var empty = await Staff.PutAsync(url, new { });
        Assert.Equal(400, empty.StatusCode);
        Assert.Equal("VALIDATION_FAILED", empty.Code);

        var stored = (await Staff.GetAsync($"/api/v1/dashboard/patients/{userId}"))["medicalInfo"];
        Assert.Equal("O+", stored.GetProperty("bloodType").GetString());
        Assert.Equal("Penicillin", stored.GetProperty("allergies").GetString());
        Assert.Equal("Asthma", stored.GetProperty("chronicConditions").GetString());
        Assert.Equal("Metformin", stored.GetProperty("medications").GetString());

        // Sending every field as null is a doctor clearing every box and pressing save, so it is accepted and clears
        // all four: presence decides, not nullness.
        var clearedAll = await Staff.PutAsync(url, new { bloodType = (string?)null, allergies = (string?)null, chronicConditions = (string?)null, medications = (string?)null });
        Assert.Equal(200, clearedAll.StatusCode);
        foreach (var field in new[] { "bloodType", "allergies", "chronicConditions", "medications" })
        {
            Assert.Equal(JsonValueKind.Null, clearedAll[field].ValueKind);
        }

        // An explicit null next to a value clears that one field, and only that one.
        await Staff.PutAsync(url, new { bloodType = "A-", allergies = "None", medications = "None" });
        var cleared = await Staff.PutAsync(url, new { medications = (string?)null, allergies = "Penicillin 500mg" });
        Assert.Equal(200, cleared.StatusCode);
        Assert.Equal(JsonValueKind.Null, cleared["medications"].ValueKind);
        Assert.Equal("Penicillin 500mg", cleared["allergies"].GetString());
        Assert.Equal("A-", cleared["bloodType"].GetString());
    }

    [Fact]
    public async Task A_clinic_only_sees_its_own_patients_and_only_the_authoring_doctor_edits()
    {
        Enable(FeatureKeys.PatientRecords);
        var (patient, userId) = await PatientWithVisitAsync();
        var stranger = await World.LoginAsync(await World.NewStaffAsync(await World.NewClinicAsync("Other")));

        Assert.Equal(404, (await stranger.GetAsync($"/api/v1/dashboard/patients/{userId}")).StatusCode);
        Assert.Empty((await stranger.GetAsync("/api/v1/dashboard/patients")).Body.EnumerateArray());
        Assert.True((await stranger.PostAsync($"/api/v1/dashboard/patients/{userId}/records", new { kind = "Note", title = "x" })).StatusCode is 403 or 404);

        var byDoctor = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/records", new { kind = "Diagnosis", title = "Caries" });
        Assert.Equal(201, byDoctor.StatusCode);
        var colleague = await World.NewDoctorAsync(Clinic, "Dr Colleague");
        var colleagueSession = await World.LoginAsync((await World.WithDbAsync(d => d.Users.FindAsync(colleague.UserId).AsTask()))!);
        Assert.True((await colleagueSession.PutAsync($"/api/v1/dashboard/records/{byDoctor.Id}", new { kind = "Note", title = "hijack" })).StatusCode is 403 or 404);
        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/records/{byDoctor.Id}", new { kind = "Diagnosis", title = "Caries (author edit)" })).StatusCode);
        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/records/{byDoctor.Id}", new { kind = "Diagnosis", title = "Caries 2" })).StatusCode);
        Assert.Equal(403, (await patient.GetAsync("/api/v1/dashboard/patients")).StatusCode);
    }

    [Fact]
    public async Task Family_member_records_are_scoped_and_shown_to_the_owner()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.FamilyAccounts);
        var (patient, userId) = await PatientWithVisitAsync();
        var omar = await NewMemberAsync(patient);

        // The clinic has seen Omar (a booking here), so his file and medical info are its business.
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = (await SlotAsync(TimeSpan.FromDays(3))).Id, serviceId = Service.Id, familyMemberId = omar.Id });
        Assert.Equal(201, booked.StatusCode);

        await Staff.PutAsync($"/api/v1/dashboard/patients/{userId}/medical-info", new { familyMemberId = omar.Id, bloodType = "A-" });
        await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/records", new { familyMemberId = omar.Id, kind = "Note", title = "Omar note", visibleToPatient = true });
        await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/records", new { kind = "Note", title = "Own note", visibleToPatient = true });

        var scoped = await Staff.GetAsync($"/api/v1/dashboard/patients/{userId}?familyMemberId={omar.Id}");
        Assert.Equal("Omar note", Assert.Single(scoped["records"].EnumerateArray()).GetProperty("title").GetString());
        Assert.Equal("A-", scoped["medicalInfo"].GetProperty("bloodType").GetString());

        var mine = await patient.GetAsync($"/api/v1/me/records?familyMemberId={omar.Id}");
        Assert.Equal("Omar note", Assert.Single(mine["entries"].EnumerateArray()).GetProperty("title").GetString());
    }

    [Fact]
    public async Task The_file_lists_only_the_family_members_this_clinic_has_seen()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.FamilyAccounts);
        var (patient, userId) = await PatientWithVisitAsync();
        var neverBooked = await NewMemberAsync(patient, "Nour");

        var detail = await Staff.GetAsync($"/api/v1/dashboard/patients/{userId}");
        Assert.Empty(detail["familyMembers"].EnumerateArray());

        // once the member has a visit here, the clinic sees them
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = (await SlotAsync(TimeSpan.FromDays(3))).Id, serviceId = Service.Id, familyMemberId = neverBooked.Id });
        Assert.Equal(201, booked.StatusCode);

        detail = await Staff.GetAsync($"/api/v1/dashboard/patients/{userId}");
        Assert.Equal(neverBooked.Id, Assert.Single(detail["familyMembers"].EnumerateArray()).GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Attachment_upload_accepts_pdf_and_rejects_other_types()
    {
        Enable(FeatureKeys.PatientRecords);
        var (patient, userId) = await PatientWithVisitAsync();
        var entry = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/records", new { kind = "Attachment", title = "X-ray", visibleToPatient = true });

        async Task<HttpResponseMessage> UploadAsync(string name, string type, byte[] bytes)
        {
            using var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type);
            form.Add(file, "file", name);
            return await DoctorSession.Client.PutAsync($"/api/v1/dashboard/records/{entry.Id}/attachment", form);
        }

        var ok = await UploadAsync("scan.pdf", "application/pdf", "%PDF-1.4\n%test\n"u8.ToArray());
        Assert.Equal(System.Net.HttpStatusCode.OK, ok.StatusCode);
        var bad = await UploadAsync("run.exe", "application/octet-stream", [1, 2, 3]);
        Assert.True((int)bad.StatusCode is 400 or 415 or 422);
        Assert.NotNull(Assert.Single((await patient.GetAsync("/api/v1/me/records"))["entries"].EnumerateArray()).GetProperty("attachmentUrl").GetString());
    }

    private async Task<HttpResponseMessage> UploadPngAsync(Guid id)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0]);
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        form.Add(file, "file", "consent.png");
        return await DoctorSession.Client.PutAsync($"/api/v1/dashboard/records/{id}/attachment", form);
    }

    [Fact]
    public async Task A_signed_consent_is_locked_but_an_unsigned_one_can_still_be_removed()
    {
        Enable(FeatureKeys.PatientRecords);
        var (_, userId) = await PatientWithVisitAsync();
        var consent = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/records", new { kind = "Consent", title = "Consent: general treatment" });
        Assert.Equal(201, consent.StatusCode);
        Assert.False(consent["signedByGuardian"].GetBoolean());

        // Before the signed image is attached it may still change (this is the cleanup after a failed upload).
        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/records/{consent.Id}", new { kind = "Consent", title = "Consent: general treatment 2" })).StatusCode);
        var abandoned = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/records", new { kind = "Consent", title = "Consent: abandoned" });
        Assert.Equal(204, (await DoctorSession.DeleteAsync($"/api/v1/dashboard/records/{abandoned.Id}")).StatusCode);

        Assert.Equal(System.Net.HttpStatusCode.OK, (await UploadPngAsync(consent.Id)).StatusCode);

        var edit = await DoctorSession.PutAsync($"/api/v1/dashboard/records/{consent.Id}", new { kind = "Note", title = "Changed" });
        Assert.Equal(409, edit.StatusCode);
        Assert.Equal("RECORD_LOCKED", edit.Code);
        var delete = await DoctorSession.DeleteAsync($"/api/v1/dashboard/records/{consent.Id}");
        Assert.Equal(409, delete.StatusCode);
        Assert.Equal("RECORD_LOCKED", delete.Code);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await UploadPngAsync(consent.Id)).StatusCode);

        var detail = await Staff.GetAsync($"/api/v1/dashboard/patients/{userId}");
        var kept = Assert.Single(detail["records"].EnumerateArray(), r => r.GetProperty("id").GetGuid() == consent.Id);
        Assert.Equal("Consent: general treatment 2", kept.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Other_record_kinds_stay_editable_after_an_attachment()
    {
        Enable(FeatureKeys.PatientRecords);
        var (_, userId) = await PatientWithVisitAsync();
        var xray = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/records", new { kind = "Attachment", title = "X-ray" });
        Assert.Equal(System.Net.HttpStatusCode.OK, (await UploadPngAsync(xray.Id)).StatusCode);
        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/records/{xray.Id}", new { kind = "Attachment", title = "X-ray 2" })).StatusCode);
        Assert.Equal(204, (await DoctorSession.DeleteAsync($"/api/v1/dashboard/records/{xray.Id}")).StatusCode);
    }

    [Fact]
    public async Task A_consent_for_a_child_is_recorded_as_signed_by_the_guardian()
    {
        Enable(FeatureKeys.FamilyAccounts, FeatureKeys.PatientRecords);
        var (patient, userId) = await PatientWithVisitAsync();
        var child = await NewMemberAsync(patient, "Salma");
        var adult = await patient.PostAsync("/api/v1/me/family", new { fullName = "Mona", relation = "Spouse" });
        Assert.Equal(201, adult.StatusCode);
        // Both have a booking here, so the clinic may write their records.
        Assert.Equal(201, (await patient.PostAsync("/api/v1/appointments", new { slotId = (await SlotAsync(TimeSpan.FromDays(3))).Id, serviceId = Service.Id, familyMemberId = child.Id })).StatusCode);
        Assert.Equal(201, (await patient.PostAsync("/api/v1/appointments", new { slotId = (await SlotAsync(TimeSpan.FromDays(4))).Id, serviceId = Service.Id, familyMemberId = adult.Id })).StatusCode);

        var forChild = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/records", new { kind = "Consent", title = "Consent", familyMemberId = child.Id });
        Assert.True(forChild["signedByGuardian"].GetBoolean());
        var forSpouse = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/records", new { kind = "Consent", title = "Consent", familyMemberId = adult.Id });
        Assert.False(forSpouse["signedByGuardian"].GetBoolean());
        var note = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/records", new { kind = "Note", title = "Note", familyMemberId = child.Id });
        Assert.False(note["signedByGuardian"].GetBoolean());
    }

    /// <summary>Turns one switch on or off for one clinic, the way the platform admin's console does.</summary>
    private async Task OverrideAsync(Guid clinicId, string key, bool enabled)
    {
        await SetAsync(async d =>
        {
            var row = await d.ClinicFeatureOverrides.FirstOrDefaultAsync(o => o.ClinicId == clinicId && o.Key == key);
            if (row is null)
            {
                d.ClinicFeatureOverrides.Add(new ClinicFeatureOverride { ClinicId = clinicId, Key = key, Enabled = enabled, UpdatedAt = DateTime.UtcNow });
            }
            else
            {
                row.Enabled = enabled;
            }

            await d.SaveChangesAsync();
        });
        await Factory.Services.GetRequiredService<ClinicFeatureOverrides>().RefreshAsync();
    }

    // The switch belongs to the clinic that wrote the record. A patient belongs to no clinic, so asking for the caller's
    // clinic fell back to the deployment default, where patient records are off, and shut the patient out of records
    // their own clinic had shared.
    [Fact]
    public async Task Patient_reads_records_against_the_clinic_that_wrote_them()
    {
        Disable(FeatureKeys.PatientRecords);
        await OverrideAsync(Clinic.Id, FeatureKeys.PatientRecords, true);
        var (patient, userId) = await PatientWithVisitAsync();

        // Nothing shared yet, but the visit puts them in the clinic that has the switch on: an empty list, not a 403.
        var nothingYet = await patient.GetAsync("/api/v1/me/records");
        Assert.Equal(200, nothingYet.StatusCode);
        Assert.Empty(nothingYet.Body.GetProperty("entries").EnumerateArray());

        var shared = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/records", new { kind = "Prescription", title = "Amoxicillin", visibleToPatient = true });
        Assert.Equal(201, shared.StatusCode);

        var mine = await patient.GetAsync("/api/v1/me/records");
        Assert.Equal(200, mine.StatusCode);
        Assert.Equal("Amoxicillin", Assert.Single(mine.Body.GetProperty("entries").EnumerateArray()).GetProperty("title").GetString());
    }

    // A clinic that keeps patient records off shares nothing with the patient, and the file behind an entry it wrote
    // earlier is refused for that clinic, not for the patient's missing one.
    [Fact]
    public async Task A_clinic_that_keeps_patient_records_off_shares_nothing()
    {
        Enable(FeatureKeys.PatientRecords);
        var (patient, userId) = await PatientWithVisitAsync();
        var shared = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/records", new { kind = "Prescription", title = "Amoxicillin", visibleToPatient = true });
        Assert.Equal(201, shared.StatusCode);

        await OverrideAsync(Clinic.Id, FeatureKeys.PatientRecords, false);

        var mine = await patient.GetAsync("/api/v1/me/records");
        Assert.Equal(200, mine.StatusCode);
        Assert.Empty(mine.Body.GetProperty("entries").EnumerateArray());
        var refused = await patient.GetAsync($"/api/v1/me/records/{shared.Id}/attachment");
        Assert.Equal(403, refused.StatusCode);
        Assert.Equal("FEATURE_DISABLED", refused.Code);
    }
    // Two clinics, one switch each: what the patient sees is the clinic that wrote the entry, not the deployment and not
    // the other clinic.
    [Fact]
    public async Task Records_follow_the_switch_of_the_clinic_that_wrote_them()
    {
        Enable(FeatureKeys.PatientRecords);
        var other = await World.NewClinicAsync("Other");
        var otherDoctor = await World.NewDoctorAsync(other);
        var otherStaff = await World.LoginAsync(await World.NewStaffAsync(other));
        var otherDoctorSession = await World.LoginAsync((await World.WithDbAsync(d => d.Users.FindAsync(otherDoctor.UserId).AsTask()))!);
        var patient = await World.NewPatientAsync();
        await patient.PutAsync("/api/v1/me", new { fullName = "Hala Samir" });
        var userId = patient.User!.Id;
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(3), otherDoctor));

        Assert.Equal(201, (await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/records", new { kind = "Prescription", title = "Amoxicillin", visibleToPatient = true })).StatusCode);
        Assert.Equal(201, (await otherDoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/records", new { kind = "Prescription", title = "Other clinic note", visibleToPatient = true })).StatusCode);

        // The deployment default goes off and only this clinic keeps it on.
        Disable(FeatureKeys.PatientRecords);
        await OverrideAsync(Clinic.Id, FeatureKeys.PatientRecords, true);
        await OverrideAsync(other.Id, FeatureKeys.PatientRecords, false);

        var mine = await patient.GetAsync("/api/v1/me/records");
        Assert.Equal(200, mine.StatusCode);
        Assert.Equal("Amoxicillin", Assert.Single(mine.Body.GetProperty("entries").EnumerateArray()).GetProperty("title").GetString());
    }

    // Nothing shared and the patient's own clinic keeps the switch off: refused, and the message follows the language asked for.
    [Fact]
    public async Task Nothing_shared_and_the_clinic_off_is_refused_in_the_language_asked_for()
    {
        Disable(FeatureKeys.PatientRecords);
        await OverrideAsync(Clinic.Id, FeatureKeys.PatientRecords, false);
        var (patient, _) = await PatientWithVisitAsync();

        var arabic = await patient.GetAsync("/api/v1/me/records");
        Assert.Equal(403, arabic.StatusCode);
        Assert.Equal("FEATURE_DISABLED", arabic.Code);

        var english = await patient.GetAsync("/api/v1/me/records", language: "en");
        Assert.Equal(403, english.StatusCode);
        Assert.Equal("FEATURE_DISABLED", english.Code);
        Assert.NotEqual(arabic.Body.GetProperty("title").GetString(), english.Body.GetProperty("title").GetString());
    }

    // The record door is the patient's own: staff and doctors have the dashboard, never /me/records.
    [Fact]
    public async Task Only_the_patient_reads_me_records()
    {
        Enable(FeatureKeys.PatientRecords);
        var (patient, _) = await PatientWithVisitAsync();

        Assert.Equal(403, (await Staff.GetAsync("/api/v1/me/records")).StatusCode);
        Assert.Equal(403, (await DoctorSession.GetAsync("/api/v1/me/records")).StatusCode);
        Assert.Equal(200, (await patient.GetAsync("/api/v1/me/records")).StatusCode);
    }

    // A family member's entries answer to the same rule: the clinic that wrote them, with the switch on.
    [Fact]
    public async Task A_family_member_reads_records_against_the_clinic_too()
    {
        Enable(FeatureKeys.FamilyAccounts);
        Disable(FeatureKeys.PatientRecords);
        await OverrideAsync(Clinic.Id, FeatureKeys.PatientRecords, true);
        var (patient, userId) = await PatientWithVisitAsync();
        var omar = await NewMemberAsync(patient);
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = (await SlotAsync(TimeSpan.FromDays(3))).Id, serviceId = Service.Id, familyMemberId = omar.Id });
        Assert.Equal(201, booked.StatusCode);

        var posted = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{userId}/records", new { familyMemberId = omar.Id, kind = "Note", title = "Omar note", visibleToPatient = true });
        Assert.Equal(201, posted.StatusCode);

        var mine = await patient.GetAsync($"/api/v1/me/records?familyMemberId={omar.Id}");
        Assert.Equal(200, mine.StatusCode);
        Assert.Equal("Omar note", Assert.Single(mine.Body.GetProperty("entries").EnumerateArray()).GetProperty("title").GetString());
    }
}

public class MessagingTests(PostgresFixture db) : Phase2TestBase(db)
{
    private Task<int> CountAsync(Guid userId, MessageChannel channel) =>
        World.WithDbAsync(d => d.OutboundMessages.CountAsync(m => m.UserId == userId && m.Channel == channel));

    [Fact]
    public async Task User_profile_exposes_and_updates_the_opt_ins()
    {
        var patient = await World.NewPatientAsync();

        var me = await patient.GetAsync("/api/v1/me");
        Assert.True(me["whatsAppOptIn"].GetBoolean());
        Assert.True(me["marketingOptIn"].GetBoolean());

        var updated = await patient.PutAsync("/api/v1/me", new { whatsAppOptIn = false, marketingOptIn = false });
        Assert.False(updated["whatsAppOptIn"].GetBoolean());
        Assert.False((await patient.GetAsync("/api/v1/me"))["marketingOptIn"].GetBoolean());
    }

    [Fact]
    public async Task Whatsapp_goes_to_opted_in_users_only_while_the_feature_is_on_and_everything_is_logged()
    {
        var optedIn = await World.NewPatientAsync();
        var optedOut = await World.NewPatientAsync();
        await optedOut.PutAsync("/api/v1/me", new { whatsAppOptIn = false });
        await RegisterDeviceAsync(optedIn);

        await World.BookAsync(optedIn, await SlotAsync(TimeSpan.FromDays(2)));
        Assert.Equal(0, await CountAsync(optedIn.User!.Id, MessageChannel.WhatsApp)); // feature off
        Assert.Equal(1, await CountAsync(optedIn.User.Id, MessageChannel.Push));

        Enable(FeatureKeys.WhatsappReminders);
        await World.BookAsync(optedIn, await SlotAsync(TimeSpan.FromDays(3)));
        await World.BookAsync(optedOut, await SlotAsync(TimeSpan.FromDays(4)));

        Assert.Equal(1, await CountAsync(optedIn.User.Id, MessageChannel.WhatsApp));
        Assert.Equal(0, await CountAsync(optedOut.User!.Id, MessageChannel.WhatsApp));
        var row = await World.WithDbAsync(d => d.OutboundMessages.AsNoTracking().FirstAsync(m => m.UserId == optedIn.User.Id && m.Channel == MessageChannel.WhatsApp));
        Assert.Equal("appointment.confirmed", row.Kind);
        Assert.Equal(MessageStatus.Sent, row.Status);
        Assert.Equal(optedIn.User.Phone, row.To);
    }

    [Fact]
    public async Task Dashboard_outbox_is_filterable_and_scoped_to_the_clinic()
    {
        Enable(FeatureKeys.WhatsappReminders);
        var patient = await World.NewPatientAsync();
        await RegisterDeviceAsync(patient);
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));

        var all = await Staff.GetAsync("/api/v1/dashboard/messages");
        Assert.Equal(200, all.StatusCode);
        Assert.True(all["items"].GetArrayLength() >= 2);
        var whatsApp = await Staff.GetAsync("/api/v1/dashboard/messages?channel=WhatsApp");
        Assert.All(whatsApp["items"].EnumerateArray(), m => Assert.Equal("WhatsApp", m.GetProperty("channel").GetString()));

        var other = await World.LoginAsync(await World.NewStaffAsync(await World.NewClinicAsync("Other")));
        Assert.Empty((await other.GetAsync("/api/v1/dashboard/messages"))["items"].EnumerateArray());
        Assert.Equal(403, (await patient.GetAsync("/api/v1/dashboard/messages")).StatusCode);
    }
}

