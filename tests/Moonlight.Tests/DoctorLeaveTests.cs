using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Doctor leave (doctorLeave): a doctor's own days away from the clinic. The clinic admin manages every doctor's leaves,
// a doctor his own, reception none of them. A leave closes the doctor's calendar only: his slots are not bookable on
// its days, the public slots answer names the day, the repeat helper skips it with its own reason, and the bookings
// already made there stay until the clinic cancels or moves them through the ordinary routes. A cancelled leave keeps
// its row: the history is read backwards, never rewritten.
public class DoctorLeaveTests(PostgresFixture db) : Phase2TestBase(db)
{
    private string Leaves(Guid doctorId) => $"/api/v1/dashboard/doctors/{doctorId}/leaves";

    private string Slots(Guid doctorId) => $"/api/v1/dashboard/doctors/{doctorId}/slots";

    // One open slot at ten in the morning on a clinic day, in the shape the slot route takes.
    private object SlotBody(DateOnly day, int hour = 10)
    {
        Assert.True(ClinicTime.TryLocalToUtc(day.ToDateTime(new TimeOnly(hour, 0)), Cairo, out var start));
        return new
        {
            startsAt = start.ToString("yyyy-MM-ddTHH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
            endsAt = start.AddMinutes(30).ToString("yyyy-MM-ddTHH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    private Task<Resp> LeaveAsync(Session session, Guid doctorId, DateOnly from, DateOnly to, string? reason = "إجازة سنوية") =>
        session.PostAsync(Leaves(doctorId), new
        {
            fromDate = from.ToString("yyyy-MM-dd"),
            toDate = to.ToString("yyyy-MM-dd"),
            reason,
        });

    private Task<DateOnly> DayAsync(int offset) => Task.FromResult(ClinicTime.LocalDate(Now, Cairo).AddDays(offset));

    [Fact]
    public async Task The_admin_creates_a_leave_and_cancelling_it_keeps_the_row()
    {
        Enable(FeatureKeys.DoctorLeave);
        var from = await DayAsync(3);
        var to = await DayAsync(5);

        var created = await LeaveAsync(ClinicAdmin, Doctor.Id, from, to);
        Assert.Equal(201, created.StatusCode);
        var leaveId = created.Id;
        Assert.True(created["isActive"].GetBoolean());
        Assert.Equal("إجازة سنوية", created["reason"].GetString());

        // The doctor reads his own calendar and sees the leave with its reason.
        var list = await DoctorSession.GetAsync(Leaves(Doctor.Id));
        Assert.Equal(200, list.StatusCode);
        Assert.Single(list.Body.EnumerateArray());

        var cancelled = await ClinicAdmin.PostAsync($"{Leaves(Doctor.Id)}/{leaveId}/cancel", new { note = "رجع بدري" });
        Assert.Equal(200, cancelled.StatusCode);
        Assert.False(cancelled["isActive"].GetBoolean());
        Assert.Equal("رجع بدري", cancelled["cancelNote"].GetString());

        // The row stays, with its days and its note.
        var rows = await World.WithDbAsync(d => d.DoctorLeaves.AsNoTracking().Where(l => l.Id == leaveId).ToListAsync());
        var row = Assert.Single(rows);
        Assert.Equal(from, row.FromDate);
        Assert.Equal(to, row.ToDate);
        Assert.NotNull(row.CancelledAt);

        // Both changes are in the clinic's audit log.
        var audit = await World.WithDbAsync(d => d.ClinicAuditLog.AsNoTracking()
            .Where(a => a.ClinicId == Clinic.Id && a.Entity == "doctorLeave" && a.EntityId == leaveId)
            .OrderBy(a => a.CreatedAt)
            .ToListAsync());
        Assert.Equal(2, audit.Count);
        Assert.Equal("doctorLeave.created", audit[0].Action);
        Assert.Equal("doctorLeave.cancelled", audit[1].Action);
    }

    [Fact]
    public async Task A_leave_that_touches_another_is_refused_and_a_gap_is_not()
    {
        Enable(FeatureKeys.DoctorLeave);
        var from = await DayAsync(3);
        var to = await DayAsync(5);
        Assert.Equal(201, (await LeaveAsync(ClinicAdmin, Doctor.Id, from, to)).StatusCode);

        var overlapping = await LeaveAsync(ClinicAdmin, Doctor.Id, to, await DayAsync(7));
        Assert.Equal(409, overlapping.StatusCode);
        Assert.Equal("LEAVE_OVERLAP", overlapping.Code);

        var reversed = await LeaveAsync(ClinicAdmin, Doctor.Id, to, from);
        Assert.Equal(400, reversed.StatusCode);

        var tooLong = await LeaveAsync(ClinicAdmin, Doctor.Id, from, from.AddDays(200));
        Assert.Equal(400, tooLong.StatusCode);

        // A leave that starts the day after the first one ends is its own leave.
        var next = await LeaveAsync(ClinicAdmin, Doctor.Id, to.AddDays(1), await DayAsync(8));
        Assert.Equal(201, next.StatusCode);
    }

    [Fact]
    public async Task Only_the_clinic_admin_or_the_doctor_himself_manages_a_leave()
    {
        Enable(FeatureKeys.DoctorLeave);
        var from = await DayAsync(3);
        var to = await DayAsync(4);

        // Reception is refused by role, before anything about the id is answered.
        var staff = await LeaveAsync(Staff, Doctor.Id, from, to);
        Assert.Equal(403, staff.StatusCode);
        Assert.Equal(403, (await Staff.GetAsync(Leaves(Doctor.Id))).StatusCode);

        // The doctor manages his own leave and only his own.
        var other = await World.NewDoctorAsync(Clinic, "Dr Other");
        var own = await LeaveAsync(DoctorSession, Doctor.Id, from, to);
        Assert.Equal(201, own.StatusCode);
        Assert.Equal(404, (await LeaveAsync(DoctorSession, other.Id, from, to)).StatusCode);
        Assert.Equal(404, (await DoctorSession.GetAsync(Leaves(other.Id))).StatusCode);

        // Another clinic's doctor does not exist here either.
        var elsewhere = await World.NewClinicAsync("Elsewhere");
        var foreign = await World.NewDoctorAsync(elsewhere);
        Assert.Equal(404, (await LeaveAsync(ClinicAdmin, foreign.Id, from, to)).StatusCode);
    }

    // The switch is the clinic's own, so it is read only for the clinic's own doctor: another clinic's doctor is not
    // found even while the switch is off, and only the clinic's own doctor answers FEATURE_DISABLED (Ahmed, Dec 21, 2026).
    [Fact]
    public async Task Another_clinics_doctor_is_not_found_while_the_switch_is_off()
    {
        Disable(FeatureKeys.DoctorLeave);
        var elsewhere = await World.NewClinicAsync("Elsewhere");
        var foreign = await World.NewDoctorAsync(elsewhere);

        var list = await ClinicAdmin.GetAsync(Leaves(foreign.Id));
        Assert.Equal(404, list.StatusCode);

        var create = await LeaveAsync(ClinicAdmin, foreign.Id, await DayAsync(3), await DayAsync(4));
        Assert.Equal(404, create.StatusCode);

        // The clinic's own doctor still answers the switch, which is what the switch is for.
        var own = await ClinicAdmin.GetAsync(Leaves(Doctor.Id));
        Assert.Equal(403, own.StatusCode);
        Assert.Equal("FEATURE_DISABLED", own.Code);
        Assert.Equal(403, (await LeaveAsync(ClinicAdmin, Doctor.Id, await DayAsync(3), await DayAsync(4))).StatusCode);
    }

    [Fact]
    public async Task The_clinic_list_shows_every_doctors_leave_to_the_admin_only()
    {
        Enable(FeatureKeys.DoctorLeave);
        var other = await World.NewDoctorAsync(Clinic, "Dr Second");
        Assert.Equal(201, (await LeaveAsync(ClinicAdmin, Doctor.Id, await DayAsync(3), await DayAsync(4))).StatusCode);
        Assert.Equal(201, (await LeaveAsync(ClinicAdmin, other.Id, await DayAsync(6), await DayAsync(7))).StatusCode);

        var all = await ClinicAdmin.GetAsync("/api/v1/dashboard/doctor-leaves");
        Assert.Equal(200, all.StatusCode);
        Assert.Equal(2, all.Body.GetArrayLength());

        Assert.Equal(403, (await Staff.GetAsync("/api/v1/dashboard/doctor-leaves")).StatusCode);
        Assert.Equal(403, (await DoctorSession.GetAsync("/api/v1/dashboard/doctor-leaves")).StatusCode);
    }

    [Fact]
    public async Task A_booking_inside_a_leave_is_doctor_on_leave_and_outside_it_books()
    {
        Enable(FeatureKeys.DoctorLeave);
        var leaveDay = await DayAsync(5);
        Assert.Equal(201, (await LeaveAsync(ClinicAdmin, Doctor.Id, leaveDay, leaveDay)).StatusCode);
        var patient = await World.NewPatientAsync();

        var inside = await LocalSlotAsync(5, 9);
        var refused = await patient.PostAsync("/api/v1/appointments", new { slotId = inside.Id });
        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("DOCTOR_ON_LEAVE", refused.Code);
        Assert.Equal(SlotStatus.Open, await World.SlotStatusAsync(inside.Id));

        // The desk is refused the same way, and the slot is still open.
        var desk = await Staff.PostAsync("/api/v1/dashboard/appointments", new
        {
            slotId = inside.Id,
            patientPhone = patient.User!.Phone,
            patientName = "مريض",
        });
        Assert.Equal(409, desk.StatusCode);
        Assert.Equal("DOCTOR_ON_LEAVE", desk.Code);

        // The day before the leave is a different day and books as it always did.
        var outside = await LocalSlotAsync(4, 9);
        var booked = await World.BookAsync(patient, outside);

        // Moving that booking into the leave is refused, and moving it to a free slot outside works.
        var target = await LocalSlotAsync(5, 10);
        var moved = await Staff.PostAsync($"{Dash(booked)}/reschedule", new { slotId = target.Id });
        Assert.Equal(409, moved.StatusCode);
        Assert.Equal("DOCTOR_ON_LEAVE", moved.Code);

        var free = await LocalSlotAsync(4, 10);
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(booked)}/reschedule", new { slotId = free.Id })).StatusCode);
    }

    [Fact]
    public async Task A_leave_day_is_hidden_from_the_public_slots_and_named_in_closed_days()
    {
        Enable(FeatureKeys.DoctorLeave);
        var leaveDay = await DayAsync(4);
        await LocalSlotAsync(4, 9);
        Assert.Equal(201, (await LeaveAsync(ClinicAdmin, Doctor.Id, leaveDay, leaveDay)).StatusCode);

        var today = ClinicTime.LocalDate(Now, Cairo);
        var response = await World.Anonymous().GetAsync(
            $"/api/v1/doctors/{Doctor.Id}/slots?from={today:yyyy-MM-dd}&to={today.AddDays(7):yyyy-MM-dd}");
        Assert.Equal(200, response.StatusCode);

        var days = response["days"].EnumerateArray()
            .Select(d => DateOnly.Parse(d.GetProperty("date").GetString()!, System.Globalization.CultureInfo.InvariantCulture))
            .ToList();
        Assert.DoesNotContain(leaveDay, days);

        var closed = response["closedDays"].EnumerateArray()
            .ToDictionary(
                d => DateOnly.Parse(d.GetProperty("date").GetString()!, System.Globalization.CultureInfo.InvariantCulture),
                d => d.GetProperty("reason").GetString()!);
        Assert.Equal("DoctorLeave", closed[leaveDay]);
    }

    [Fact]
    public async Task The_repeat_helper_skips_a_leave_day_with_its_own_reason()
    {
        Enable(FeatureKeys.DoctorLeave);
        var leaveDay = await DayAsync(3);
        Assert.Equal(201, (await LeaveAsync(ClinicAdmin, Doctor.Id, leaveDay, leaveDay)).StatusCode);

        var bulk = await Staff.PostAsync($"/api/v1/dashboard/doctors/{Doctor.Id}/slots/bulk", new
        {
            fromDate = leaveDay.ToString("yyyy-MM-dd"),
            toDate = leaveDay.ToString("yyyy-MM-dd"),
            daysOfWeek = new[] { leaveDay.DayOfWeek.ToString() },
            startTime = "09:00",
            endTime = "10:00",
            slotMinutes = 30,
        });
        Assert.Equal(200, bulk.StatusCode);
        Assert.Equal(0, bulk["created"].GetInt32());
        var skipped = bulk["skippedSlots"].EnumerateArray().ToList();
        Assert.Equal(2, skipped.Count);
        Assert.All(skipped, s => Assert.Equal("doctorLeave", s.GetProperty("reason").GetString()));
    }

    [Fact]
    public async Task The_waiting_list_refuses_a_leave_day_the_same_way_a_booking_does()
    {
        Enable(FeatureKeys.DoctorLeave, FeatureKeys.WaitingList);
        var leaveDay = await DayAsync(5);
        Assert.Equal(201, (await LeaveAsync(ClinicAdmin, Doctor.Id, leaveDay, leaveDay)).StatusCode);
        var patient = await World.NewPatientAsync();

        var refused = await patient.PostAsync("/api/v1/waiting-list", new
        {
            doctorId = Doctor.Id,
            date = leaveDay.ToString("yyyy-MM-dd"),
        });
        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("DOCTOR_ON_LEAVE", refused.Code);

        // The day after the leave is a day like any other: the list takes it.
        var after = await patient.PostAsync("/api/v1/waiting-list", new
        {
            doctorId = Doctor.Id,
            date = leaveDay.AddDays(1).ToString("yyyy-MM-dd"),
        });
        Assert.Equal(201, after.StatusCode);
    }

    [Fact]
    public async Task Conflicts_show_only_this_doctors_bookings_inside_the_leave()
    {
        Enable(FeatureKeys.DoctorLeave);
        var leaveDay = await DayAsync(5);

        // The bookings come first: a leave entered afterwards is what the admin then has to deal with.
        var patient = await World.NewPatientAsync();
        var mine = await World.BookAsync(patient, await LocalSlotAsync(5, 9));
        var leave = await LeaveAsync(ClinicAdmin, Doctor.Id, leaveDay, leaveDay);
        Assert.Equal(201, leave.StatusCode);

        // Another doctor of the same clinic works that day: his booking is not this leave's business.
        var other = await World.NewDoctorAsync(Clinic, "Dr Busy");
        var otherPatient = await World.NewPatientAsync();
        await World.BookAsync(otherPatient, await LocalSlotAsync(5, 11, other));

        var conflicts = await ClinicAdmin.GetAsync($"{Leaves(Doctor.Id)}/{leave.Id}/conflicts");
        Assert.Equal(200, conflicts.StatusCode);
        var rows = conflicts.Body.EnumerateArray().ToList();
        var row = Assert.Single(rows);
        Assert.Equal(mine, row.GetProperty("id").GetGuid());

        // The doctor himself is not the one who decides what happens to those bookings.
        Assert.Equal(403, (await DoctorSession.GetAsync($"{Leaves(Doctor.Id)}/{leave.Id}/conflicts")).StatusCode);
    }

    [Fact]
    public async Task A_clinic_holiday_is_answered_before_the_leave_on_the_same_day()
    {
        Enable(FeatureKeys.DoctorLeave, FeatureKeys.HolidayCalendar);
        var leaveDay = await DayAsync(6);
        Assert.Equal(201, (await LeaveAsync(ClinicAdmin, Doctor.Id, leaveDay, leaveDay)).StatusCode);
        await World.WithDbAsync(async d =>
        {
            d.ClinicHolidays.Add(new ClinicHoliday { ClinicId = Clinic.Id, Date = leaveDay, NameAr = "عيد", NameEn = "Eid", Source = HolidaySource.Manual });
            await d.SaveChangesAsync();
            return 0;
        });

        var patient = await World.NewPatientAsync();
        var refused = await patient.PostAsync("/api/v1/appointments", new { slotId = (await LocalSlotAsync(6, 9)).Id });
        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("CLINIC_CLOSED", refused.Code);
    }

    [Fact]
    public async Task With_the_switch_off_the_routes_refuse_and_nothing_is_hidden()
    {
        // The template config has doctorLeave off: the routes answer FEATURE_DISABLED and the calendar is untouched.
        var leaveDay = await DayAsync(4);
        await World.WithDbAsync(async d =>
        {
            d.DoctorLeaves.Add(new DoctorLeave
            {
                ClinicId = Clinic.Id,
                DoctorId = Doctor.Id,
                FromDate = leaveDay,
                ToDate = leaveDay,
                CreatedByUserId = ClinicAdmin.User!.Id,
                CreatedAt = Now,
            });
            await d.SaveChangesAsync();
            return 0;
        });

        var refused = await LeaveAsync(ClinicAdmin, Doctor.Id, await DayAsync(8), await DayAsync(9));
        Assert.Equal(403, refused.StatusCode);
        Assert.Equal("FEATURE_DISABLED", refused.Code);
        Assert.Equal(403, (await ClinicAdmin.GetAsync(Leaves(Doctor.Id))).StatusCode);

        // The slot on that day is still open, still listed and still bookable.
        var slot = await LocalSlotAsync(4, 9);
        await LocalSlotAsync(4, 10);
        var patient = await World.NewPatientAsync();
        Assert.Equal(201, (await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id })).StatusCode);

        var today = ClinicTime.LocalDate(Now, Cairo);
        var response = await World.Anonymous().GetAsync(
            $"/api/v1/doctors/{Doctor.Id}/slots?from={today:yyyy-MM-dd}&to={today.AddDays(7):yyyy-MM-dd}");
        Assert.Equal(200, response.StatusCode);
        Assert.Contains(response["days"].EnumerateArray(),
            d => d.GetProperty("date").GetString() == leaveDay.ToString("yyyy-MM-dd"));
    }

    // A single slot is a piece of the doctor's calendar, so the leave closes it the way a clinic holiday does: the bulk
    // helper and the templates already skipped those days, and this was the one door left open (the owner's decision,
    // 29 Dec 2026). The answer is DOCTOR_ON_LEAVE with the day, the same code the booking refuses with.
    [Fact]
    public async Task A_single_slot_cannot_be_opened_on_a_leave_day()
    {
        Enable(FeatureKeys.DoctorLeave);
        var day = await DayAsync(3);
        Assert.Equal(201, (await LeaveAsync(ClinicAdmin, Doctor.Id, day, day)).StatusCode);

        var refused = await Staff.PostAsync(Slots(Doctor.Id), SlotBody(day));
        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("DOCTOR_ON_LEAVE", refused.Code);
        Assert.Equal(day.ToString("yyyy-MM-dd"), refused.Body.GetProperty("date").GetString());

        // The day after is his again, so the refusal is the leave and not the whole calendar.
        Assert.Equal(201, (await Staff.PostAsync(Slots(Doctor.Id), SlotBody(day.AddDays(1)))).StatusCode);
    }

    // With the switch off the leave means nothing at all, exactly as before the feature existed.
    [Fact]
    public async Task With_the_switch_off_a_single_slot_opens_on_a_leave_day()
    {
        Enable(FeatureKeys.DoctorLeave);
        var day = await DayAsync(3);
        Assert.Equal(201, (await LeaveAsync(ClinicAdmin, Doctor.Id, day, day)).StatusCode);

        Disable(FeatureKeys.DoctorLeave);
        Assert.Equal(201, (await Staff.PostAsync(Slots(Doctor.Id), SlotBody(day))).StatusCode);
    }

    // A cancelled leave keeps its row for the history and gives the day back: the slot opens again.
    [Fact]
    public async Task A_cancelled_leave_opens_the_day_for_a_single_slot_again()
    {
        Enable(FeatureKeys.DoctorLeave);
        var day = await DayAsync(3);
        var leaveId = (await LeaveAsync(ClinicAdmin, Doctor.Id, day, day)).Id;
        Assert.Equal(409, (await Staff.PostAsync(Slots(Doctor.Id), SlotBody(day))).StatusCode);

        Assert.Equal(200, (await ClinicAdmin.PostAsync($"{Leaves(Doctor.Id)}/{leaveId}/cancel", new { note = "رجع بدري" })).StatusCode);
        Assert.Equal(201, (await Staff.PostAsync(Slots(Doctor.Id), SlotBody(day))).StatusCode);
    }

    // The desk may not read the leaves themselves (reception is refused there) and still has to grey those days out, so
    // the slot calendar carries the dates in X-Leave-Dates: the dates only, never the reason (the owner's decision,
    // 29 Dec 2026).
    [Fact]
    public async Task The_slot_calendar_carries_the_leave_dates_and_never_the_reason()
    {
        Enable(FeatureKeys.DoctorLeave);
        var day = await DayAsync(3);
        Assert.Equal(201, (await LeaveAsync(ClinicAdmin, Doctor.Id, day, day, "إجازة سنوية")).StatusCode);

        var url = $"{Slots(Doctor.Id)}?from={day.AddDays(-1):yyyy-MM-dd}&to={day.AddDays(1):yyyy-MM-dd}";
        var response = await Staff.Client.GetAsync(url);
        Assert.Equal(200, (int)response.StatusCode);
        var dates = response.Headers.TryGetValues("X-Leave-Dates", out var values) ? string.Join(",", values) : "";
        Assert.Equal(day.ToString("yyyy-MM-dd"), dates);
        Assert.DoesNotContain("إجازة سنوية", await response.Content.ReadAsStringAsync());

        // With the switch off the calendar says nothing about leaves at all.
        Disable(FeatureKeys.DoctorLeave);
        var off = await Staff.Client.GetAsync(url);
        Assert.Equal(200, (int)off.StatusCode);
        Assert.False(off.Headers.Contains("X-Leave-Dates"));
    }
}
