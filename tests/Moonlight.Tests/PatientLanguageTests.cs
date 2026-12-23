using Moonlight.Api.Domain;

namespace Moonlight.Tests;

// F1.2: the desk words its WhatsApp reminder in the patient's language, so the dashboard payload has to say which one.
public class PatientLanguageTests(PostgresFixture db) : AppointmentTestBase(db)
{
    private string Tomorrow()
    {
        var day = ClinicTime.LocalDate(Now, Cairo).AddDays(1);
        return $"from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}";
    }

    [Fact]
    public async Task The_agenda_row_and_the_drawer_both_say_which_language_the_patient_reads()
    {
        // Each patient gets his own hour: two slots for the same doctor may not overlap.
        var slot = await LocalSlotAsync(1, 10);
        var patient = await World.NewPatientAsync();
        var id = await World.BookAsync(patient, slot);
        Assert.Equal(200, (await patient.PutAsync("/api/v1/me", new { preferredLanguage = "en" })).StatusCode);

        // Two mapper paths: the row feeds the agenda list, the entity overload feeds the detail.
        var row = (await Staff.GetAsync($"/api/v1/dashboard/appointments?{Tomorrow()}"))["items"].EnumerateArray()
            .Single(x => x.GetProperty("id").GetGuid() == id);
        Assert.Equal("en", row.GetProperty("patientLanguage").GetString());
        Assert.Equal("en", (await Staff.GetAsync(Dash(id)))["patientLanguage"].GetString());

        // A patient who never chose reads Arabic, the clinic's own language.
        var arabicSlot = await LocalSlotAsync(1, 11);
        var arabic = await World.NewPatientAsync();
        var arabicId = await World.BookAsync(arabic, arabicSlot);
        var arabicRow = (await Staff.GetAsync($"/api/v1/dashboard/appointments?{Tomorrow()}"))["items"].EnumerateArray()
            .Single(x => x.GetProperty("id").GetGuid() == arabicId);
        Assert.Equal("ar", arabicRow.GetProperty("patientLanguage").GetString());
        Assert.Equal("ar", (await Staff.GetAsync(Dash(arabicId)))["patientLanguage"].GetString());
    }
}
