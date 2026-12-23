using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Records;

namespace Moonlight.Tests;

// F3.2: one tap writes one prescription from one of the doctor's own templates. The template is a wording, never a
// record of care, so what it produces is a normal Prescription entry - consent, access log and audit included - and a
// template that belongs to another doctor or another clinic is not found rather than refused.
public class PrescriptionTemplateApplyTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Templates = "/api/v1/dashboard/prescription-templates";

    private static object Template(string name, params string[] drugs) => new
    {
        name,
        items = drugs.Select(drug => new
        {
            drug,
            dose = "500 mg",
            frequency = "3 times a day",
            duration = "5 days",
            instructions = "after food",
        }).ToArray(),
    };

    private static string ApplyUrl(Guid userId, Guid templateId) =>
        $"/api/v1/dashboard/patients/{userId}/prescription-templates/{templateId}";

    private Task<int> PrescriptionsAsync(Guid userId) =>
        World.WithDbAsync(d => d.PatientRecordEntries.CountAsync(r => r.PatientUserId == userId && r.Kind == RecordKind.Prescription));

    private async Task<Session> DoctorInAsync(Clinic clinic)
    {
        var doctor = await World.NewDoctorAsync(clinic);
        return await World.LoginAsync((await World.WithDbAsync(d => d.Users.FindAsync(doctor.UserId).AsTask()))!);
    }

    // The record path only knows a patient this clinic has actually seen, so every apply test books one first.
    private async Task<(Session Patient, Guid UserId)> PatientInClinicAsync()
    {
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));
        return (patient, patient.User!.Id);
    }

    [Fact]
    public async Task One_tap_writes_exactly_one_prescription_carrying_the_template_text()
    {
        Enable(FeatureKeys.PrescriptionTemplates);
        var (patient, userId) = await PatientInClinicAsync();
        var template = await DoctorSession.PostAsync(Templates, Template("روشتة برد", "Paracetamol", "Vitamin C"));
        Assert.Equal(201, template.StatusCode);

        var applied = await DoctorSession.PostAsync(ApplyUrl(userId, template.Id), new { visibleToPatient = true });
        Assert.Equal(201, applied.StatusCode);
        Assert.Equal("Prescription", applied["kind"].GetString());
        Assert.Equal("روشتة برد", applied["title"].GetString());
        Assert.Equal(
            "Paracetamol - 500 mg - 3 times a day - 5 days - after food\nVitamin C - 500 mg - 3 times a day - 5 days - after food",
            applied["body"].GetString());
        Assert.Equal(1, await PrescriptionsAsync(userId));

        // The template is untouched: it is a wording, so applying it twice writes two prescriptions and changes nothing.
        Assert.Equal(201, (await DoctorSession.PostAsync(ApplyUrl(userId, template.Id), new { visibleToPatient = true })).StatusCode);
        Assert.Equal(2, await PrescriptionsAsync(userId));
        var templates = await DoctorSession.GetAsync(Templates);
        Assert.Equal(1, templates.Body.GetArrayLength());
        Assert.Equal(2, templates.Body[0].GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task The_visit_it_is_written_from_is_the_one_on_the_entry()
    {
        Enable(FeatureKeys.PrescriptionTemplates);
        var patient = await World.NewPatientAsync();
        var appointment = await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));
        var template = await DoctorSession.PostAsync(Templates, Template("روشتة برد", "Paracetamol"));

        var applied = await DoctorSession.PostAsync(
            ApplyUrl(patient.User!.Id, template.Id),
            new { appointmentId = appointment, visibleToPatient = true });

        Assert.Equal(201, applied.StatusCode);
        Assert.Equal(appointment, applied["appointmentId"].GetGuid());
        Assert.Equal(Doctor.Id, applied["doctorId"].GetGuid());
    }

    [Fact]
    public async Task Another_doctors_template_is_not_found()
    {
        Enable(FeatureKeys.PrescriptionTemplates);
        var (_, userId) = await PatientInClinicAsync();
        var mine = await DoctorSession.PostAsync(Templates, Template("روشتة برد", "Paracetamol"));

        var other = await DoctorInAsync(Clinic);
        var refused = await other.PostAsync(ApplyUrl(userId, mine.Id), new { visibleToPatient = true });

        Assert.Equal(404, refused.StatusCode);
        Assert.Equal(0, await PrescriptionsAsync(userId));
    }

    [Fact]
    public async Task Another_clinics_template_is_not_found()
    {
        Enable(FeatureKeys.PrescriptionTemplates);
        var (_, userId) = await PatientInClinicAsync();
        var mine = await DoctorSession.PostAsync(Templates, Template("روشتة برد", "Paracetamol"));

        var elsewhere = await DoctorInAsync(await World.NewClinicAsync("Elsewhere"));
        var refused = await elsewhere.PostAsync(ApplyUrl(userId, mine.Id), new { visibleToPatient = true });

        Assert.Equal(404, refused.StatusCode);
        Assert.Equal(0, await PrescriptionsAsync(userId));
    }

    [Fact]
    public async Task The_switch_off_and_a_caller_without_records_write_are_refused()
    {
        Enable(FeatureKeys.PrescriptionTemplates);
        var (_, userId) = await PatientInClinicAsync();
        var template = await DoctorSession.PostAsync(Templates, Template("روشتة برد", "Paracetamol"));
        Assert.Equal(201, template.StatusCode);

        Disable(FeatureKeys.PrescriptionTemplates);
        var off = await DoctorSession.PostAsync(ApplyUrl(userId, template.Id), new { visibleToPatient = true });
        Assert.Equal(403, off.StatusCode);
        Assert.Equal("FEATURE_DISABLED", off.Code);

        Enable(FeatureKeys.PrescriptionTemplates);
        foreach (var session in new[] { Staff, ClinicAdmin })
        {
            var refused = await session.PostAsync(ApplyUrl(userId, template.Id), new { visibleToPatient = true });
            Assert.Equal(403, refused.StatusCode);
        }

        Assert.Equal(0, await PrescriptionsAsync(userId));
    }

    [Fact]
    public async Task A_template_line_without_a_drug_cannot_become_a_prescription()
    {
        Enable(FeatureKeys.PrescriptionTemplates);
        var (_, userId) = await PatientInClinicAsync();
        var template = await DoctorSession.PostAsync(Templates, Template("سطر فاضي", "Paracetamol"));
        Assert.Equal(201, template.StatusCode);

        // Written straight to the table, the way a bad import or an old row would: the endpoint refuses rather than
        // filing a prescription with an empty bullet in it.
        await World.WithDbAsync(async d =>
        {
            var row = await d.PrescriptionTemplateItems.FirstAsync(i => i.TemplateId == template.Id);
            row.Drug = "   ";
            await d.SaveChangesAsync();
            return 0;
        });

        var refused = await DoctorSession.PostAsync(ApplyUrl(userId, template.Id), new { visibleToPatient = true });
        Assert.Equal(400, refused.StatusCode);
        Assert.Equal(ErrorCodes.ValidationFailed, refused.Code);
        Assert.Equal(0, await PrescriptionsAsync(userId));
    }

    [Fact]
    public async Task The_entry_appears_on_the_patients_own_record_list()
    {
        Enable(FeatureKeys.PrescriptionTemplates, FeatureKeys.PatientRecords);
        var (patient, userId) = await PatientInClinicAsync();
        var template = await DoctorSession.PostAsync(Templates, Template("روشتة برد", "Paracetamol"));

        var applied = await DoctorSession.PostAsync(ApplyUrl(userId, template.Id), new { visibleToPatient = true });
        Assert.Equal(201, applied.StatusCode);

        var mine = await patient.GetAsync("/api/v1/me/records");
        var entry = Assert.Single(mine["entries"].EnumerateArray());
        Assert.Equal(applied.Id, entry.GetProperty("id").GetGuid());
        Assert.Equal("Prescription", entry.GetProperty("kind").GetString());
        Assert.Equal("روشتة برد", entry.GetProperty("title").GetString());
        Assert.Equal(applied["body"].GetString(), entry.GetProperty("body").GetString());
    }

    // The record path decides who sees the entry, and a prescription written from a template is no different: hidden
    // unless the caller says otherwise, exactly like a hand-written one.
    [Fact]
    public async Task Hidden_from_the_patient_unless_the_caller_says_otherwise()
    {
        Enable(FeatureKeys.PrescriptionTemplates, FeatureKeys.PatientRecords);
        var (patient, userId) = await PatientInClinicAsync();
        var template = await DoctorSession.PostAsync(Templates, Template("روشتة برد", "Paracetamol"));

        var applied = await DoctorSession.PostAsync(ApplyUrl(userId, template.Id), new { visibleToPatient = false });
        Assert.Equal(201, applied.StatusCode);

        Assert.Empty((await patient.GetAsync("/api/v1/me/records"))["entries"].EnumerateArray());
    }
}

// The renderer is one file on purpose: F3 question 1 (free text or structured lines) is Ahmed's and unanswered, so
// this is the only place that changes when he answers.
public class PrescriptionTemplateRendererTests
{
    private static PrescriptionTemplateItem Line(string drug, string? dose = null, string? frequency = null, string? duration = null, string? instructions = null, int order = 0) =>
        new() { Drug = drug, Dose = dose, Frequency = frequency, Duration = duration, Instructions = instructions, SortOrder = order };

    [Fact]
    public void A_line_is_the_drug_then_whatever_was_filled_in()
    {
        Assert.Equal("Paracetamol - 500 mg - 3 times a day", PrescriptionTemplateRenderer.RenderLine(Line("Paracetamol", "500 mg", "3 times a day")));
        Assert.Equal("Paracetamol", PrescriptionTemplateRenderer.RenderLine(Line(" Paracetamol ")));
    }

    [Fact]
    public void A_template_is_one_drug_per_line_in_the_saved_order()
    {
        var text = PrescriptionTemplateRenderer.Render([Line("Second", order: 1), Line("First", order: 0)]);
        Assert.Equal("First\nSecond", text);
    }

    [Fact]
    public void A_line_without_a_drug_is_refused()
    {
        var refused = Assert.Throws<ApiException>(() => PrescriptionTemplateRenderer.RenderLine(Line("  ")));
        Assert.Equal(ErrorCodes.ValidationFailed, refused.Code);
    }
}
