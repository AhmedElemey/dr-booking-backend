using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// F3.1: a doctor's own prescription templates. The switch is off in the shipped config, so every test that exercises
// the endpoints turns it on first.
public class PrescriptionTemplateTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Url = "/api/v1/dashboard/prescription-templates";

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

    private async Task<Session> DoctorInAsync(Clinic clinic)
    {
        var doctor = await World.NewDoctorAsync(clinic);
        return await World.LoginAsync((await World.WithDbAsync(d => d.Users.FindAsync(doctor.UserId).AsTask()))!);
    }

    [Fact]
    public async Task A_doctor_saves_lists_edits_and_deletes_his_own_template()
    {
        Enable(FeatureKeys.PrescriptionTemplates);
        Assert.Equal(0, (await DoctorSession.GetAsync(Url)).Body.GetArrayLength());

        var created = await DoctorSession.PostAsync(Url, Template("روشتة برد", "Paracetamol", "Vitamin C"));
        Assert.Equal(201, created.StatusCode);
        Assert.Equal("روشتة برد", created["name"].GetString());
        Assert.Equal(2, created["items"].GetArrayLength());
        Assert.Equal("Paracetamol", created["items"][0].GetProperty("drug").GetString());
        Assert.Equal("500 mg", created["items"][0].GetProperty("dose").GetString());
        Assert.Equal("after food", created["items"][1].GetProperty("instructions").GetString());

        var listed = await DoctorSession.GetAsync(Url);
        Assert.Equal(1, listed.Body.GetArrayLength());
        Assert.Equal(created.Id, listed.Body[0].GetProperty("id").GetGuid());

        var edited = await DoctorSession.PutAsync($"{Url}/{created.Id}", Template("روشتة برد", "Paracetamol"));
        Assert.Equal(200, edited.StatusCode);
        Assert.Equal(created.Id, edited.Id);
        Assert.Equal(1, edited["items"].GetArrayLength());
        Assert.Equal("Paracetamol", edited["items"][0].GetProperty("drug").GetString());

        Assert.Equal(204, (await DoctorSession.DeleteAsync($"{Url}/{created.Id}")).StatusCode);
        Assert.Equal(0, (await DoctorSession.GetAsync(Url)).Body.GetArrayLength());
    }

    [Fact]
    public async Task Another_doctor_in_the_same_clinic_sees_nothing_of_his_and_gets_404_on_his_id()
    {
        Enable(FeatureKeys.PrescriptionTemplates);
        var mine = await DoctorSession.PostAsync(Url, Template("روشتة برد", "Paracetamol"));
        Assert.Equal(201, mine.StatusCode);

        var other = await DoctorInAsync(Clinic);
        Assert.Equal(0, (await other.GetAsync(Url)).Body.GetArrayLength());
        Assert.Equal(404, (await other.PutAsync($"{Url}/{mine.Id}", Template("روشتة برد", "Paracetamol"))).StatusCode);
        Assert.Equal(404, (await other.DeleteAsync($"{Url}/{mine.Id}")).StatusCode);

        // The name is the doctor's own, so the other doctor may use it for his own template.
        Assert.Equal(201, (await other.PostAsync(Url, Template("روشتة برد", "Ibuprofen"))).StatusCode);
        Assert.Equal(1, (await DoctorSession.GetAsync(Url)).Body.GetArrayLength());
    }

    [Fact]
    public async Task Another_clinics_doctor_gets_404_too()
    {
        Enable(FeatureKeys.PrescriptionTemplates);
        var mine = await DoctorSession.PostAsync(Url, Template("روشتة برد", "Paracetamol"));
        Assert.Equal(201, mine.StatusCode);

        var elsewhere = await DoctorInAsync(await World.NewClinicAsync("Elsewhere"));
        Assert.Equal(0, (await elsewhere.GetAsync(Url)).Body.GetArrayLength());
        Assert.Equal(404, (await elsewhere.PutAsync($"{Url}/{mine.Id}", Template("روشتة برد", "Paracetamol"))).StatusCode);
        Assert.Equal(404, (await elsewhere.DeleteAsync($"{Url}/{mine.Id}")).StatusCode);
    }

    [Fact]
    public async Task The_switch_off_is_403_and_a_member_without_records_write_is_403()
    {
        Disable(FeatureKeys.PrescriptionTemplates);
        var off = await DoctorSession.GetAsync(Url);
        Assert.Equal(403, off.StatusCode);
        Assert.Equal("FEATURE_DISABLED", off.Code);

        Enable(FeatureKeys.PrescriptionTemplates);
        Assert.Equal(403, (await Staff.GetAsync(Url)).StatusCode);
        Assert.Equal(403, (await Staff.PostAsync(Url, Template("من الديسك", "Paracetamol"))).StatusCode);
    }

    [Fact]
    public async Task The_limits_and_an_empty_drug_are_refused()
    {
        Enable(FeatureKeys.PrescriptionTemplates);

        // Thirty lines is the ceiling and thirty-one is refused.
        Assert.Equal(201, (await DoctorSession.PostAsync(Url, Template("تلاتين سطر", Enumerable.Range(1, 30).Select(i => $"Drug {i}").ToArray()))).StatusCode);
        Assert.Equal(400, (await DoctorSession.PostAsync(Url, Template("واحد وتلاتين", Enumerable.Range(1, 31).Select(i => $"Drug {i}").ToArray()))).StatusCode);

        Assert.Equal(400, (await DoctorSession.PostAsync(Url, Template("سطر فاضي", "Paracetamol", ""))).StatusCode);
        Assert.Equal(400, (await DoctorSession.PostAsync(Url, new { name = "من غير سطور", items = Array.Empty<object>() })).StatusCode);
        Assert.Equal(400, (await DoctorSession.PostAsync(Url, new { name = "", items = new[] { new { drug = "Paracetamol" } } })).StatusCode);

        // One name per doctor inside one clinic. The refusal carries its own code, so the dashboard answers in Arabic
        // instead of passing on the API's English field message (B16, Dec 23, 2026).
        Assert.Equal(201, (await DoctorSession.PostAsync(Url, Template("اسم مكرر", "Paracetamol"))).StatusCode);
        var duplicate = await DoctorSession.PostAsync(Url, Template("اسم مكرر", "Ibuprofen"));
        Assert.Equal(409, duplicate.StatusCode);
        Assert.Equal("PRESCRIPTION_TEMPLATE_NAME_TAKEN", duplicate.Body.GetProperty("code").GetString());

        // Fifty templates is the ceiling; the fifty-first is refused.
        for (var index = 3; index <= 50; index++)
        {
            Assert.Equal(201, (await DoctorSession.PostAsync(Url, Template($"قالب {index}", "Paracetamol"))).StatusCode);
        }

        Assert.Equal(400, (await DoctorSession.PostAsync(Url, Template("قالب 51", "Paracetamol"))).StatusCode);
    }

    [Fact]
    public async Task A_body_that_carries_a_patient_or_an_appointment_is_refused()
    {
        Enable(FeatureKeys.PrescriptionTemplates);

        var withPatient = await DoctorSession.PostAsync(Url, new
        {
            name = "بمريض",
            items = new[] { new { drug = "Paracetamol" } },
            patientUserId = Guid.NewGuid(),
        });
        Assert.Equal(400, withPatient.StatusCode);

        var withAppointment = await DoctorSession.PostAsync(Url, new
        {
            name = "بموعد",
            items = new[] { new { drug = "Paracetamol" } },
            appointmentId = Guid.NewGuid(),
        });
        Assert.Equal(400, withAppointment.StatusCode);

        Assert.Equal(0, (await DoctorSession.GetAsync(Url)).Body.GetArrayLength());
    }

    // Claude's review of F3.1: the same person is a doctor in two clinics, and each clinic keeps its own list. The token
    // answers for one clinic at a time, and the doctor row it carries has to be that clinic's row.
    [Fact]
    public async Task One_person_who_is_a_doctor_in_two_clinics_keeps_a_list_in_each()
    {
        Enable(FeatureKeys.PrescriptionTemplates);
        var mine = await DoctorSession.PostAsync(Url, Template("في العيادة أ", "Paracetamol"));
        Assert.Equal(201, mine.StatusCode);

        var second = await World.NewClinicAsync("Second clinic");
        await World.WithDbAsync(async d =>
        {
            d.Doctors.Add(new Doctor
            {
                UserId = Doctor.UserId,
                ClinicId = second.Id,
                SpecialtyId = Doctor.SpecialtyId,
                Slug = "two-clinic-" + Guid.NewGuid().ToString("N")[..6],
                NameAr = "د",
                NameEn = "Dr Two",
                IsPublished = false,
                CreatedAt = Now,
            });
            d.Memberships.Add(new Membership { UserId = Doctor.UserId, ClinicId = second.Id, Role = UserRole.Doctor, CreatedAt = Now });
            await d.SaveChangesAsync();
            return 0;
        });

        var inSecond = await SwitchToAsync(DoctorSession, second.Id);
        Assert.Equal(0, (await inSecond.GetAsync(Url)).Body.GetArrayLength());
        Assert.Equal(404, (await inSecond.PutAsync($"{Url}/{mine.Id}", Template("في العيادة أ", "Paracetamol"))).StatusCode);
        Assert.Equal(404, (await inSecond.DeleteAsync($"{Url}/{mine.Id}")).StatusCode);
        Assert.Equal(1, (await DoctorSession.GetAsync(Url)).Body.GetArrayLength());
    }

    // The same session, answering for another clinic it holds a membership in: the clinic switch mints the token.
    private async Task<Session> SwitchToAsync(Session session, Guid clinicId)
    {
        var switched = await session.PostAsync("/api/v1/auth/clinic", new { clinicId });
        Assert.Equal(200, switched.StatusCode);
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", switched["accessToken"].GetString()!);
        return new Session(client);
    }
}
