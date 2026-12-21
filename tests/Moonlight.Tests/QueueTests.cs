using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Live queue: check-in on the day, one patient with the doctor at a time, the queue ordered for staff,
// and the patient sees their position. Behind the liveQueue feature.
public class QueueTests(PostgresFixture db) : Phase2TestBase(db, new Dictionary<string, string?> { ["Jwt:AccessTokenMinutes"] = "2880" })
{
    private const string QueueUrl = "/api/v1/dashboard/appointments/queue";

    // The pinned clock can be hours behind the real one, and JWT expiry is checked against the real clock, so tokens get a long lifetime here.
    // Fixed at 12:00 Cairo time so the +2h/+3h slots never cross the clinic-local midnight, whatever time CI runs.
    protected override DateTimeOffset? PinnedNow
    {
        get
        {
            var cairoNow = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Cairo);
            var noon = new DateTime(cairoNow.Year, cairoNow.Month, cairoNow.Day, 12, 0, 0, DateTimeKind.Unspecified);
            return new DateTimeOffset(noon, Cairo.GetUtcOffset(noon));
        }
    }

    private async Task<(Guid Id, Session Patient)> BookedTodayAsync(TimeSpan fromNow)
    {
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(fromNow);
        var id = await World.BookAsync(patient, slot);
        OpenTheVisit(slot);
        return (id, patient);
    }

    // A blocked account still has its visit in the queue, and the desk sees the mark before it takes the next booking
    // from them: the row carries the flag, and the reason stays with the admin (Ahmed, Dec 21, 2026).
    [Fact]
    public async Task The_queue_marks_a_blocked_patient()
    {
        Enable(FeatureKeys.LiveQueue, FeatureKeys.PatientBlock);
        var (id, patient) = await BookedTodayAsync(TimeSpan.FromHours(2));
        var blocked = await ClinicAdmin.PostAsync($"/api/v1/dashboard/patient-blocks/{patient.User!.Id}", new { reason = "إساءة للموظفين" });
        Assert.Equal(201, blocked.StatusCode);

        var queue = await Staff.GetAsync(QueueUrl);
        Assert.Equal(200, queue.StatusCode);
        var row = queue.Body.EnumerateArray().Single(e => e.GetProperty("appointment").GetProperty("id").GetGuid() == id);
        Assert.True(row.GetProperty("appointment").GetProperty("blocked").GetBoolean());
        Assert.DoesNotContain("reason", row.GetProperty("appointment").EnumerateObject().Select(f => f.Name));
    }

    [Fact]
    public async Task Check_in_more_than_an_hour_before_the_slot_is_refused()
    {
        Enable(FeatureKeys.LiveQueue);
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2));
        var id = await World.BookAsync(patient, slot);

        var early = await Staff.PostAsync($"{Dash(id)}/check-in");
        Assert.Equal(409, early.StatusCode);
        Assert.Equal("VISIT_NOT_OPEN", early.Code);

        // Inside the hour the desk opens the visit, as it always did.
        OpenTheVisit(slot);
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(id)}/check-in")).StatusCode);
    }

    // The desk reads this sentence, so it says the rule that actually refuses it: an hour before the slot, with no
    // "on the day of the appointment" (Ahmed, Dec 20, 2026).
    [Fact]
    public void The_early_check_in_message_says_an_hour_before_the_slot()
    {
        Assert.Equal("تسجيل الوصول وبدء الكشف متاحان قبل الموعد بساعة على الأكثر.", ErrorCodes.DetailOf(ErrorCodes.VisitNotOpen, "ar"));
        Assert.Equal("Access and the visit start no more than an hour before the slot.", ErrorCodes.DetailOf(ErrorCodes.VisitNotOpen, "en"));
    }

    [Fact]
    public async Task Starting_a_visit_before_its_window_is_refused()
    {
        Enable(FeatureKeys.LiveQueue);
        var patient = await World.NewPatientAsync();
        var id = await World.BookAsync(patient, await SlotAsync(TimeSpan.FromHours(3)));
        // Checked in earlier than the rule allows (a row the old build could have left behind): the start is still shut.
        await World.WithDbAsync(async d =>
        {
            var appointment = await d.Appointments.FirstAsync(a => a.Id == id);
            appointment.Status = AppointmentStatus.CheckedIn;
            appointment.CheckedInAt = Now;
            await d.SaveChangesAsync();
            return true;
        });

        var early = await Staff.PostAsync($"{Dash(id)}/start");
        Assert.Equal(409, early.StatusCode);
        Assert.Equal("VISIT_NOT_OPEN", early.Code);
    }

    [Fact]
    public async Task Check_in_puts_the_visit_in_the_queue_and_the_patient_sees_the_position()
    {
        Enable(FeatureKeys.LiveQueue);
        var (id, patient) = await BookedTodayAsync(TimeSpan.FromHours(2));

        var checkedIn = await Staff.PostAsync($"{Dash(id)}/check-in");
        Assert.Equal(200, checkedIn.StatusCode);
        Assert.Equal("CheckedIn", checkedIn["status"].GetString());
        Assert.NotEqual(default, checkedIn["checkedInAt"].GetDateTime());

        var queue = await Staff.GetAsync(QueueUrl);
        Assert.Equal(200, queue.StatusCode);
        var rows = queue.Body.EnumerateArray().ToList();
        Assert.Single(rows);
        Assert.Equal(1, rows[0].GetProperty("position").GetInt32());
        Assert.Equal(id, rows[0].GetProperty("appointment").GetProperty("id").GetGuid());

        var view = await patient.GetAsync(Patient(id));
        Assert.Equal("CheckedIn", view["status"].GetString());
        Assert.Equal(1, view["queuePosition"].GetInt32());
    }

    [Fact]
    public async Task A_checked_in_visit_can_be_cancelled_by_staff_before_the_slot_starts()
    {
        Enable(FeatureKeys.LiveQueue);
        var (id, _) = await BookedTodayAsync(TimeSpan.FromHours(2));
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(id)}/check-in")).StatusCode);

        var cancelled = await Staff.PostAsync($"{Dash(id)}/cancel");
        Assert.Equal(200, cancelled.StatusCode);
        Assert.Equal("Cancelled", cancelled["status"].GetString());

        var queue = await Staff.GetAsync(QueueUrl);
        Assert.Empty(queue.Body.EnumerateArray());
    }

    [Fact]
    public async Task Check_in_before_the_visit_day_is_rejected()
    {
        Enable(FeatureKeys.LiveQueue);
        var patient = await World.NewPatientAsync();
        var id = await World.BookAsync(patient, await LocalSlotAsync(2, 10));

        var response = await Staff.PostAsync($"{Dash(id)}/check-in");
        Assert.Equal(409, response.StatusCode);
    }

    [Fact]
    public async Task Start_requires_check_in_and_the_doctor_sees_one_patient_at_a_time()
    {
        Enable(FeatureKeys.LiveQueue);
        var (first, _) = await BookedTodayAsync(TimeSpan.FromHours(2));
        var (second, secondPatient) = await BookedTodayAsync(TimeSpan.FromHours(3));

        // Start before check-in is rejected.
        Assert.Equal(409, (await Staff.PostAsync($"{Dash(first)}/start")).StatusCode);

        Assert.Equal(200, (await Staff.PostAsync($"{Dash(first)}/check-in")).StatusCode);
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(second)}/check-in")).StatusCode);

        var started = await Staff.PostAsync($"{Dash(first)}/start");
        Assert.Equal(200, started.StatusCode);
        Assert.Equal("InProgress", started["status"].GetString());
        Assert.NotEqual(default, started["startedAt"].GetDateTime());

        // The doctor is busy: the second visit cannot start, and the patient sees position 2.
        Assert.Equal(409, (await Staff.PostAsync($"{Dash(second)}/start")).StatusCode);
        Assert.Equal(2, (await secondPatient.GetAsync(Patient(second)))["queuePosition"].GetInt32());

        // Completing the first visit frees the doctor.
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(first)}/complete")).StatusCode);
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(second)}/start")).StatusCode);

        // The queue orders the in-progress visit first.
        var rows = (await Staff.GetAsync(QueueUrl)).Body.EnumerateArray().ToList();
        Assert.Equal(second, rows[0].GetProperty("appointment").GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task The_queue_and_its_transitions_answer_403_while_the_feature_is_off()
    {
        var (id, _) = await BookedTodayAsync(TimeSpan.FromHours(2));

        Assert.Equal(403, (await Staff.GetAsync(QueueUrl)).StatusCode);
        Assert.Equal(403, (await Staff.PostAsync($"{Dash(id)}/check-in")).StatusCode);
        Assert.Equal(403, (await Staff.PostAsync($"{Dash(id)}/start")).StatusCode);
    }

    [Fact]
    public async Task A_late_patient_stays_in_the_queue_after_the_slot_time_passes()
    {
        Enable(FeatureKeys.LiveQueue);
        var (id, _) = await BookedTodayAsync(TimeSpan.FromHours(2));

        Factory.Clock.Advance(TimeSpan.FromMinutes(150));

        var rows = (await Staff.GetAsync(QueueUrl)).Body.EnumerateArray().ToList();
        Assert.Equal(id, Assert.Single(rows).GetProperty("appointment").GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task An_in_progress_visit_from_an_earlier_day_does_not_block_the_doctor_today()
    {
        Enable(FeatureKeys.LiveQueue);
        var (stale, _) = await BookedTodayAsync(TimeSpan.FromHours(2));
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(stale)}/check-in")).StatusCode);
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(stale)}/start")).StatusCode);

        // The visit was never closed; two days later the doctor starts a new one.
        Factory.Clock.Advance(TimeSpan.FromDays(2));
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2));
        var id = await World.BookAsync(patient, slot);
        OpenTheVisit(slot);
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(id)}/check-in")).StatusCode);

        Assert.Equal(200, (await Staff.PostAsync($"{Dash(id)}/start")).StatusCode);
    }

    [Fact]
    public async Task A_video_visit_with_the_doctor_opens_its_video_link_outside_the_normal_window()
    {
        Enable(FeatureKeys.LiveQueue, FeatureKeys.VideoConsultation);
        await World.WithDbAsync(async d => await d.Doctors.Where(x => x.Id == Doctor.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.OffersVideo, true)));
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2));
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, mode = "Video" });
        Assert.Equal(201, booked.StatusCode);
        var id = booked.Id;

        Assert.Equal("VIDEO_NOT_OPEN", (await patient.GetAsync($"{Patient(id)}/video")).Code);

        Factory.Clock.Advance(TimeSpan.FromMinutes(100));
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(id)}/check-in")).StatusCode);
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(id)}/start")).StatusCode);
        Factory.Clock.Advance(TimeSpan.FromHours(6));

        Assert.Equal(200, (await patient.GetAsync($"{Patient(id)}/video")).StatusCode);
        Assert.Equal(200, (await Staff.GetAsync($"{Dash(id)}/video")).StatusCode);
    }
}
