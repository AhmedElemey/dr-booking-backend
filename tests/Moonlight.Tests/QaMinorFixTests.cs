using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The QA report's backend minors (Dec 12, 2026): two answers that misled the person reading them, and the booking
// status the docs disagreed with.
public class QaMinorFixTests(PostgresFixture db) : Phase2TestBase(db)
{
    // DEF-06: the dashboard agenda answered 200 with an empty page for a range whose end is before its start, while
    // the slots and the reports refused the same range with 400. An empty page reads as "a day with no visits".
    [Fact]
    public async Task An_inverted_date_range_is_a_validation_error_on_the_agenda_too()
    {
        var today = ClinicTime.LocalDate(Now, Cairo);
        var agenda = await Staff.GetAsync($"/api/v1/dashboard/appointments?from={today.AddDays(2):yyyy-MM-dd}&to={today:yyyy-MM-dd}");
        Assert.Equal(400, agenda.StatusCode);
        Assert.Equal(ErrorCodes.ValidationFailed, agenda.Code);
        Assert.Contains("to", agenda.Body.GetProperty("errors").EnumerateObject().Select(e => e.Name));

        // The range in the right order still answers.
        var forward = await Staff.GetAsync($"/api/v1/dashboard/appointments?from={today:yyyy-MM-dd}&to={today.AddDays(2):yyyy-MM-dd}");
        Assert.Equal(200, forward.StatusCode);
    }

    // DEF-08: a method that does not exist at a route answered 400 VALIDATION_FAILED ("some fields are invalid"),
    // which told the caller to fix a body instead of telling them the operation is not there.
    [Fact]
    public async Task A_method_that_does_not_exist_is_405_and_not_a_validation_failure()
    {
        // There is no POST /dashboard/clinic: the clinic's own row is read and changed, never created.
        // (This case used to be POST /dashboard/doctors, until item 14 gave that route a POST: the clinic admin adds a
        // doctor from the dashboard, Dec 17, 2026.)
        var response = await Staff.PostAsync("/api/v1/dashboard/clinic", new { name = "x" });
        Assert.Equal(405, response.StatusCode);
        Assert.Equal(ErrorCodes.MethodNotAllowed, response.Code);
        Assert.NotEqual(ErrorCodes.ValidationFailed, response.Code);

        // The methods that do exist at that route are unaffected.
        Assert.Equal(200, (await Staff.GetAsync("/api/v1/dashboard/clinic")).StatusCode);
        Assert.Equal(200, (await Staff.GetAsync("/api/v1/dashboard/doctors")).StatusCode);
    }

    // DEF-04: the 201 carries Pending while the clinic approves bookings, and the docs said Confirmed and did not
    // list Pending at all. The behaviour is right; this pins it so a change to it is a decision.
    [Fact]
    public async Task A_booking_answers_with_the_status_the_clinic_asked_for()
    {
        Enable(FeatureKeys.ManualReview);
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(3));
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id });
        Assert.Equal(201, booked.StatusCode);
        Assert.Equal(nameof(AppointmentStatus.Pending), booked.Body.GetProperty("status").GetString());
    }
}
