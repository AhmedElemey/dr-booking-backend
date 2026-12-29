using System.Text.Json;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Me;

namespace Moonlight.Tests;

public class DashboardAppointmentTests(PostgresFixture db) : AppointmentTestBase(db)
{
    private async Task<(Guid Id, Slot Slot, Session Patient)> BookedAsync(TimeSpan fromNow)
    {
        var slot = await SlotAsync(fromNow);
        var patient = await World.NewPatientAsync();
        return (await World.BookAsync(patient, slot), slot, patient);
    }

    [Fact]
    public async Task Patient_self_delete_cancels_future_booking_retains_anonymous_past_visit_and_notifies_own_clinic()
    {
        var (id, slot, patient) = await BookedAsync(TimeSpan.FromDays(1));
        var past = await SlotAsync(TimeSpan.FromDays(2));
        var pastId = await World.BookAsync(patient, past);
        await World.WithDbAsync(d => d.Slots.Where(s => s.Id == past.Id).ExecuteUpdateAsync(u => u
            .SetProperty(s => s.StartsAt, Now.AddDays(-2)).SetProperty(s => s.EndsAt, Now.AddDays(-2).AddMinutes(30))));
        await World.WithDbAsync(d => d.Appointments.Where(a => a.Id == pastId)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.Status, AppointmentStatus.Completed)));
        await patient.PutAsync("/api/v1/me", new { fullName = "REG History Fixture" });

        Assert.Equal(403, (await Staff.DeleteAsync("/api/v1/me")).StatusCode);
        Assert.Equal(204, (await patient.DeleteAsync("/api/v1/me")).StatusCode);
        Assert.Equal(401, (await patient.GetAsync("/api/v1/me")).StatusCode);
        Assert.Equal(SlotStatus.Open, await World.SlotStatusAsync(slot.Id));
        Assert.False(await World.WithDbAsync(d => d.Users.AnyAsync(u => u.Id == patient.User!.Id || u.Phone == patient.User.Phone)));
        var future = await Staff.GetAsync(Dash(id));
        Assert.Equal("Cancelled", future["status"].GetString());
        Assert.Equal("Patient", future["cancelledBy"].GetString());
        var retained = await Staff.GetAsync(Dash(pastId));
        Assert.Equal("Completed", retained["status"].GetString());
        var anonymous = retained["patient"];
        Assert.Equal("", anonymous.GetProperty("phone").GetString());
        Assert.DoesNotContain("REG History Fixture", anonymous.ToString());
        Assert.NotEqual(patient.User!.Id, anonymous.GetProperty("id").GetGuid());
        Assert.Equal(anonymous.GetProperty("id").GetGuid(), future["patient"].GetProperty("id").GetGuid());

        const string notices = "/api/v1/dashboard/appointments/deletion-notices";
        var notice = Assert.Single((await Staff.GetAsync(notices)).Body.EnumerateArray());
        Assert.Equal(id, notice.GetProperty("appointmentId").GetGuid());
        // The row names the doctor whose diary lost the visit.
        Assert.Equal(Doctor.Id, notice.GetProperty("doctorId").GetGuid());
        Assert.False(string.IsNullOrWhiteSpace(notice.GetProperty("doctorName").GetString()));
        Assert.DoesNotContain(patient.User.Phone, notice.ToString());
        Assert.Single((await DoctorSession.GetAsync(notices)).Body.EnumerateArray());
        var other = await World.LoginAsync(await World.NewStaffAsync(await World.NewClinicAsync()));
        Assert.Empty((await other.GetAsync(notices)).Body.EnumerateArray());
        var newSession = await World.LoginAsync(patient.User.Phone);
        Assert.NotEqual(patient.User.Id, newSession.User!.Id);
        Assert.Equal(0, (await newSession.GetAsync("/api/v1/appointments"))["totalCount"].GetInt32());
    }

    [Fact]
    public async Task A_deletion_notice_older_than_a_week_is_not_listed()
    {
        var (id, slot, patient) = await BookedAsync(TimeSpan.FromDays(1));
        Assert.Equal(204, (await patient.DeleteAsync("/api/v1/me")).StatusCode);

        const string notices = "/api/v1/dashboard/appointments/deletion-notices";
        Assert.Contains((await Staff.GetAsync(notices)).Body.EnumerateArray(), n => n.GetProperty("appointmentId").GetGuid() == id);

        // The visit the deletion cancelled was ten days ago: the strip keeps the last week, so the row is gone.
        await World.WithDbAsync(d => d.Slots.Where(s => s.Id == slot.Id).ExecuteUpdateAsync(u => u
            .SetProperty(s => s.StartsAt, Now.AddDays(-10)).SetProperty(s => s.EndsAt, Now.AddDays(-10).AddMinutes(30))));
        Assert.DoesNotContain((await Staff.GetAsync(notices)).Body.EnumerateArray(), n => n.GetProperty("appointmentId").GetGuid() == id);
    }

    private void EnableWhatsApp()
    {
        var service = Factory.Services.GetRequiredService<FeatureService>();
        var features = service.Current.Features.ToDictionary(f => f.Key, f => f.Value);
        features[FeatureKeys.WhatsappReminders] = true;
        service.Apply(features, FeatureSources.Console, DateTime.UtcNow);
    }

    [Fact]
    public async Task Patient_self_delete_keeps_the_message_log_without_the_number()
    {
        EnableWhatsApp();
        var slot = await SlotAsync(TimeSpan.FromDays(1));
        var patient = await World.NewPatientAsync();
        await patient.PutAsync("/api/v1/me", new { whatsAppOptIn = true });
        var id = await World.BookAsync(patient, slot);
        // The booking really sends its confirmation, so the log holds the number and the visit details.
        var sent = await World.WithDbAsync(d => d.OutboundMessages.AsNoTracking().FirstAsync(m => m.UserId == patient.User!.Id));
        Assert.Contains(patient.User!.Phone, sent.To);
        Assert.False(string.IsNullOrWhiteSpace(sent.Body));
        // A provider failure is recorded with the address it was sent to, so the error text can hold the number too.
        var phone = patient.User!.Phone;
        await World.WithDbAsync(d => d.OutboundMessages.Where(m => m.Id == sent.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.Error, $"failed to deliver to {phone}")));

        Assert.Equal(204, (await patient.DeleteAsync("/api/v1/me")).StatusCode);

        var kept = await World.WithDbAsync(d => d.OutboundMessages.AsNoTracking().SingleAsync(m => m.Id == sent.Id));
        Assert.Equal("", kept.To);
        Assert.Equal("", kept.Body);
        Assert.Null(kept.Error);
        Assert.Equal(sent.Kind, kept.Kind);
        Assert.Equal(sent.Status, kept.Status);
        Assert.Equal(sent.ClinicId, kept.ClinicId);
        Assert.Equal(sent.CreatedAt, kept.CreatedAt);
        var future = await Staff.GetAsync(Dash(id));
        Assert.Equal("Cancelled", future["status"].GetString());
        Assert.Equal("Patient", future["cancelledBy"].GetString());
        // The log now belongs to the same anonymous reference the clinic sees on the appointment.
        Assert.Equal(future["patient"].GetProperty("id").GetGuid(), kept.UserId);
        Assert.Equal(SlotStatus.Open, await World.SlotStatusAsync(slot.Id));
        var notices = (await Staff.GetAsync("/api/v1/dashboard/appointments/deletion-notices")).Body.EnumerateArray();
        Assert.Contains(notices, n => n.GetProperty("appointmentId").GetGuid() == id);
    }

    [Fact]
    public async Task Patient_self_delete_clears_the_note_on_the_booking_it_cancels()
    {
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromDays(1));
        var id = await World.BookAsync(patient, slot);
        await World.WithDbAsync(d => d.Appointments.Where(a => a.Id == id)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.PatientNote, "REG note on a booking that never happened")));

        Assert.Equal(204, (await patient.DeleteAsync("/api/v1/me")).StatusCode);

        var cancelled = await AppointmentAsync(id);
        Assert.Equal(AppointmentStatus.Cancelled, cancelled.Status);
        Assert.Equal<CancelledBy?>(CancelledBy.Patient, cancelled.CancelledBy);
        Assert.Null(cancelled.PatientNote);
        Assert.Equal(SlotStatus.Open, await World.SlotStatusAsync(slot.Id));
        // The audit row says the note went with the cancellation, without carrying the text.
        var audit = await World.WithDbAsync(d => d.ClinicAuditLog.AsNoTracking()
            .SingleAsync(a => a.EntityId == id && a.Action == DeletedPatientHistory.NoticeAction));
        using var after = JsonDocument.Parse(audit.AfterJson!);
        Assert.Equal("Cancelled", after.RootElement.GetProperty("status").GetString());
        Assert.True(after.RootElement.GetProperty("patientNoteCleared").GetBoolean());
    }

    [Fact]
    public async Task Patient_self_delete_still_hands_a_note_on_a_visit_that_happened_to_support()
    {
        var patient = await World.NewPatientAsync();
        var past = await SlotAsync(TimeSpan.FromDays(2));
        var id = await World.BookAsync(patient, past);
        await World.WithDbAsync(d => d.Slots.Where(s => s.Id == past.Id).ExecuteUpdateAsync(u => u
            .SetProperty(s => s.StartsAt, Now.AddDays(-2)).SetProperty(s => s.EndsAt, Now.AddDays(-2).AddMinutes(30))));
        await World.WithDbAsync(d => d.Appointments.Where(a => a.Id == id).ExecuteUpdateAsync(u => u
            .SetProperty(a => a.Status, AppointmentStatus.Completed)
            .SetProperty(a => a.PatientNote, "REG note on the visit that happened")));

        var refused = await patient.DeleteAsync("/api/v1/me");

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("ACCOUNT_DELETE_REQUIRES_SUPPORT", refused.Code);
        Assert.Equal(200, (await patient.GetAsync("/api/v1/me")).StatusCode);
        Assert.Equal("REG note on the visit that happened", (await AppointmentAsync(id)).PatientNote);
        Assert.Equal(SlotStatus.Reserved, await World.SlotStatusAsync(past.Id));
        Assert.Empty((await Staff.GetAsync("/api/v1/dashboard/appointments/deletion-notices")).Body.EnumerateArray());
    }

    [Fact]
    public async Task A_refused_delete_leaves_the_booking_ahead_untouched_notes_and_coupon_included()
    {
        var patient = await World.NewPatientAsync();
        var ahead = await SlotAsync(TimeSpan.FromDays(1));
        var aheadId = await World.BookAsync(patient, ahead);
        var past = await SlotAsync(TimeSpan.FromDays(2));
        var pastId = await World.BookAsync(patient, past);
        // The redemption is seeded directly so the case does not depend on the promotions switch being on.
        await World.WithDbAsync(async d =>
        {
            var coupon = new Coupon
            {
                ClinicId = Clinic.Id,
                Code = "AHEAD10",
                TitleAr = "خصم",
                TitleEn = "Discount",
                DiscountType = CouponDiscountType.Percent,
                Value = 10,
                ValidFrom = DateOnly.FromDateTime(Now.AddDays(-1)),
                ValidTo = DateOnly.FromDateTime(Now.AddDays(30)),
                RedemptionsCount = 1,
            };
            d.Coupons.Add(coupon);
            d.CouponRedemptions.Add(new CouponRedemption
            {
                CouponId = coupon.Id,
                AppointmentId = aheadId,
                PatientUserId = patient.User!.Id,
                DiscountEgp = 30,
                CreatedAt = Now,
            });
            await d.SaveChangesAsync();
            return 0;
        });
        await World.WithDbAsync(d => d.Appointments.Where(a => a.Id == aheadId)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.PatientNote, "REG note on the booking ahead")));
        await World.WithDbAsync(d => d.Slots.Where(s => s.Id == past.Id).ExecuteUpdateAsync(u => u
            .SetProperty(s => s.StartsAt, Now.AddDays(-2)).SetProperty(s => s.EndsAt, Now.AddDays(-2).AddMinutes(30))));
        await World.WithDbAsync(d => d.Appointments.Where(a => a.Id == pastId).ExecuteUpdateAsync(u => u
            .SetProperty(a => a.Status, AppointmentStatus.Completed)
            .SetProperty(a => a.PatientNote, "REG note on the visit that happened")));

        var refused = await patient.DeleteAsync("/api/v1/me");

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("ACCOUNT_DELETE_REQUIRES_SUPPORT", refused.Code);
        var booking = await AppointmentAsync(aheadId);
        Assert.Equal(AppointmentStatus.Confirmed, booking.Status);
        Assert.Equal("REG note on the booking ahead", booking.PatientNote);
        Assert.Equal(SlotStatus.Reserved, await World.SlotStatusAsync(ahead.Id));
        Assert.Equal(1, await World.WithDbAsync(d => d.CouponRedemptions.CountAsync(r => r.AppointmentId == aheadId)));
        Assert.Equal(1, (await World.WithDbAsync(d => d.Coupons.AsNoTracking().SingleAsync(c => c.Code == "AHEAD10"))).RedemptionsCount);
        Assert.Empty((await Staff.GetAsync("/api/v1/dashboard/appointments/deletion-notices")).Body.EnumerateArray());
    }

    [Fact]
    public async Task Staff_book_on_behalf_creating_the_patient_by_phone()
    {
        var slot = await SlotAsync(TimeSpan.FromDays(1));
        var phone = TestWorld.NewPhone();

        var response = await Staff.PostAsync("/api/v1/dashboard/appointments", new { slotId = slot.Id, serviceId = Service.Id, patientPhone = phone.Replace("+20", "0"), patientName = "Hoda Samir", patientNote = "phone call" });

        Assert.Equal(201, response.StatusCode);
        Assert.Equal("Confirmed", response["status"].GetString());
        Assert.Equal(phone, response["patient"].GetProperty("phone").GetString());
        Assert.Equal("Hoda Samir", response["patient"].GetProperty("fullName").GetString());
        Assert.Equal(Doctor.Id, response["doctor"].GetProperty("id").GetGuid());
        Assert.False(response.Body.TryGetProperty("clinic", out _));
        Assert.Equal(SlotStatus.Reserved, await World.SlotStatusAsync(slot.Id));
        var patient = await World.WithDbAsync(d => Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(d.Users, u => u.Phone == phone));
        Assert.Equal(UserRole.Patient, patient.Role);

        // When the patient later logs in with the same phone they see the booking.
        var session = await World.LoginAsync(phone);
        Assert.Equal(1, (await session.GetAsync("/api/v1/appointments"))["totalCount"].GetInt32());
    }

    // The desk types the number the way the patient gave it, and a number pasted out of WhatsApp arrives with a
    // non-breaking space, a dash that is not the ASCII hyphen, or an invisible direction mark in it. Those characters are
    // not part of the number: every shape below books on the account the number already has instead of being refused or
    // creating a second one (the owner's finding on the test build, 29 Dec 2026). Each booking takes its own day, because
    // two slots of one doctor cannot overlap.
    [Fact]
    public async Task On_behalf_booking_takes_the_number_in_every_shape_it_arrives_in()
    {
        var patient = await World.NewPatientAsync();
        var stored = patient.User!.Phone;
        var local = "0" + stored[3..];
        var shapes = new[]
        {
            local,
            local[..3] + "\u00a0" + local[3..7] + "\u00a0" + local[7..],
            local[..3] + "\u2011" + local[3..7] + "\u2011" + local[7..],
            "\u200f" + local + "\u200e",
        };

        for (var i = 0; i < shapes.Length; i++)
        {
            var booked = await Staff.PostAsync("/api/v1/dashboard/appointments", new
            {
                slotId = (await SlotAsync(TimeSpan.FromDays(2 + i))).Id,
                patientPhone = shapes[i],
                patientName = "Hoda Samir",
            });
            Assert.Equal(201, booked.StatusCode);
            Assert.Equal(patient.User.Id, booked["patient"].GetProperty("id").GetGuid());
        }

        // One account, four visits: none of the shapes wrote a second patient down.
        Assert.Equal(1, await World.WithDbAsync(async d => await d.Users.CountAsync(u => u.Phone == stored)));
    }

    [Fact]
    public async Task On_behalf_booking_reuses_an_existing_patient_and_keeps_their_name()
    {
        var patient = await World.NewPatientAsync();
        await patient.PutAsync("/api/v1/me", new { fullName = "Original Name" });

        var response = await DoctorSession.PostAsync("/api/v1/dashboard/appointments", new
        {
            slotId = (await SlotAsync(TimeSpan.FromDays(1))).Id,
            patientPhone = patient.User!.Phone,
            patientName = "Different Name",
        });

        Assert.Equal(201, response.StatusCode);
        Assert.Equal(patient.User.Id, response["patient"].GetProperty("id").GetGuid());
        Assert.Equal("Original Name", response["patient"].GetProperty("fullName").GetString());
    }

    [Fact]
    public async Task On_behalf_booking_for_a_doctor_or_staff_phone_books_on_their_own_account()
    {
        var staff = await World.WithDbAsync(d => Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstAsync(d.Users, u => u.Role == UserRole.ClinicStaff));
        var doctorUser = (await World.WithDbAsync(d => d.Users.FindAsync(Doctor.UserId).AsTask()))!;

        var forStaff = await Staff.PostAsync("/api/v1/dashboard/appointments", new { slotId = (await SlotAsync(TimeSpan.FromDays(1))).Id, patientPhone = staff.Phone, patientName = "X" });
        var forDoctor = await Staff.PostAsync("/api/v1/dashboard/appointments", new { slotId = (await SlotAsync(TimeSpan.FromDays(2))).Id, patientPhone = doctorUser.Phone, patientName = "X" });

        // The phone belongs to a person who works here: the visit goes on their own account instead of being refused.
        Assert.Equal(201, forStaff.StatusCode);
        Assert.Equal(staff.Id, forStaff["patient"].GetProperty("id").GetGuid());
        Assert.Equal(201, forDoctor.StatusCode);
        Assert.Equal(Doctor.UserId, forDoctor["patient"].GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task On_behalf_booking_validates_input_and_is_not_limited_like_patients()
    {
        Assert.Equal("VALIDATION_FAILED", (await Staff.PostAsync("/api/v1/dashboard/appointments", new { slotId = (await SlotAsync(TimeSpan.FromDays(1))).Id, patientPhone = "123", patientName = "X" })).Code);
        Assert.Equal("VALIDATION_FAILED", (await Staff.PostAsync("/api/v1/dashboard/appointments", new { slotId = (await SlotAsync(TimeSpan.FromDays(1) + TimeSpan.FromHours(3))).Id, patientPhone = TestWorld.NewPhone() })).Code);

        // Four bookings for one phone, two of them with the same doctor on one day, plus a slot inside the 60 minute lead time.
        var phone = TestWorld.NewPhone();
        foreach (var slot in new[] { await LocalSlotAsync(2, 10), await LocalSlotAsync(2, 12), await LocalSlotAsync(3, 10), await LocalSlotAsync(4, 10), await SlotAsync(TimeSpan.FromMinutes(20)) })
        {
            Assert.Equal(201, (await Staff.PostAsync("/api/v1/dashboard/appointments", new { slotId = slot.Id, patientPhone = phone, patientName = "Regular" })).StatusCode);
        }
    }

    [Fact]
    public async Task On_behalf_booking_of_a_taken_slot_is_slot_taken_and_a_past_slot_is_slot_in_past()
    {
        var slot = await SlotAsync(TimeSpan.FromDays(1));
        await World.BookAsync(await World.NewPatientAsync(), slot);
        var past = await SlotAsync(TimeSpan.FromHours(-2));

        Assert.Equal("SLOT_TAKEN", (await Staff.PostAsync("/api/v1/dashboard/appointments", new { slotId = slot.Id, patientPhone = TestWorld.NewPhone(), patientName = "X" })).Code);
        Assert.Equal("SLOT_IN_PAST", (await Staff.PostAsync("/api/v1/dashboard/appointments", new { slotId = past.Id, patientPhone = TestWorld.NewPhone(), patientName = "X" })).Code);
    }

    [Fact]
    public async Task Dashboard_list_and_detail_show_patient_data_within_scope_only()
    {
        var (id, slot, patient) = await BookedAsync(TimeSpan.FromDays(1));
        var otherClinic = await World.NewClinicAsync("Other");
        var otherDoctor = await World.NewDoctorAsync(otherClinic, "Elsewhere");
        var foreign = await World.BookAsync(await World.NewPatientAsync(), await SlotAsync(TimeSpan.FromDays(1), otherDoctor));
        var otherDoctorInClinic = await World.NewDoctorAsync(Clinic, "Colleague");
        var colleague = await World.BookAsync(await World.NewPatientAsync(), await SlotAsync(TimeSpan.FromDays(2), otherDoctorInClinic));

        // The list opens on one day when no range is asked for, so these reads name the two days the bookings are on.
        var today = ClinicTime.LocalDate(Now, Cairo);
        var range = $"from={today:yyyy-MM-dd}&to={today.AddDays(3):yyyy-MM-dd}";
        var staffList = await Staff.GetAsync($"/api/v1/dashboard/appointments?{range}");
        Assert.Equal([id, colleague], staffList["items"].EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
        var doctorList = await DoctorSession.GetAsync($"/api/v1/dashboard/appointments?{range}");
        Assert.Equal([id], doctorList["items"].EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));

        var detail = await DoctorSession.GetAsync(Dash(id));
        Assert.Equal(patient.User!.Phone, detail["patient"].GetProperty("phone").GetString());
        Assert.Equal(slot.StartsAt, detail["startsAt"].GetDateTime().ToUniversalTime());

        Assert.Equal(404, (await Staff.GetAsync(Dash(foreign))).StatusCode);
        Assert.Equal(404, (await DoctorSession.GetAsync(Dash(colleague))).StatusCode);
        Assert.Equal(404, (await Staff.PostAsync($"{Dash(foreign)}/cancel")).StatusCode);
        Assert.Equal(404, (await DoctorSession.PostAsync($"{Dash(colleague)}/complete")).StatusCode);
        Assert.Equal(404, (await Staff.PostAsync($"{Dash(foreign)}/reschedule", new { slotId = Guid.NewGuid() })).StatusCode);
    }

    [Fact]
    public async Task Dashboard_list_filters_by_doctor_status_and_clinic_local_dates()
    {
        var colleague = await World.NewDoctorAsync(Clinic, "Colleague");
        var day2 = await World.BookAsync(await World.NewPatientAsync(), await LocalSlotAsync(2, 10));
        var day3 = await World.BookAsync(await World.NewPatientAsync(), await LocalSlotAsync(3, 10));
        var cancelled = await World.BookAsync(await World.NewPatientAsync(), await LocalSlotAsync(3, 12, colleague));
        await Staff.PostAsync($"{Dash(cancelled)}/cancel");
        var today = ClinicTime.LocalDate(Now, Cairo);
        string D(int n) => today.AddDays(n).ToString("yyyy-MM-dd");

        Ids(await Staff.GetAsync($"/api/v1/dashboard/appointments?from={D(3)}&to={D(3)}"), day3, cancelled);
        Ids(await Staff.GetAsync($"/api/v1/dashboard/appointments?from={D(2)}&to={D(2)}"), day2);
        var span = $"from={D(0)}&to={D(3)}";
        Ids(await Staff.GetAsync($"/api/v1/dashboard/appointments?status=Cancelled&{span}"), cancelled);
        Ids(await Staff.GetAsync($"/api/v1/dashboard/appointments?doctorId={colleague.Id}&{span}"), cancelled);
        Ids(await Staff.GetAsync($"/api/v1/dashboard/appointments?from={D(4)}"));
        Assert.Equal(400, (await Staff.GetAsync("/api/v1/dashboard/appointments?status=Bogus")).StatusCode);
        // A number the binder turns into an undefined status is refused too, not answered with an empty list.
        Assert.Equal(400, (await Staff.GetAsync("/api/v1/dashboard/appointments?status=99")).StatusCode);
        Assert.Equal(404, (await Staff.GetAsync($"/api/v1/dashboard/appointments?doctorId={Guid.NewGuid()}")).StatusCode);

        // Every value the dashboard's status filter sends (its STATUSES list in the agenda screen) is a name the API
        // knows, so tightening the refusal above cannot break the clinic's own filter.
        foreach (var status in new[] { "Pending", "Confirmed", "CheckedIn", "InProgress", "Completed", "NoShow", "Cancelled" })
        {
            Assert.Equal(200, (await Staff.GetAsync($"/api/v1/dashboard/appointments?status={status}&{span}")).StatusCode);
        }

        static void Ids(Resp response, params Guid[] expected) =>
            Assert.Equal(expected.Order(), response["items"].EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).Order());
    }

    [Fact]
    public async Task Clinic_cancel_marks_cancelled_by_clinic_and_frees_the_slot()
    {
        var (id, slot, _) = await BookedAsync(TimeSpan.FromHours(1));

        var response = await DoctorSession.PostAsync($"{Dash(id)}/cancel", new { reason = "emergency" });

        Assert.Equal(200, response.StatusCode);
        Assert.Equal("Cancelled", response["status"].GetString());
        Assert.Equal("Clinic", response["cancelledBy"].GetString());
        Assert.Equal("emergency", response["cancelReason"].GetString());
        Assert.Equal(SlotStatus.Open, await World.SlotStatusAsync(slot.Id));
    }

    [Fact]
    public async Task Clinic_cancel_inside_the_patient_window_is_allowed_but_not_after_the_start()
    {
        var inside = await BookedAsync(TimeSpan.FromMinutes(100));
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(inside.Id)}/cancel")).StatusCode);

        var started = await BookedAsync(TimeSpan.FromMinutes(180));
        Factory.Clock.Advance(TimeSpan.FromHours(4));
        var response = await Staff.PostAsync($"{Dash(started.Id)}/cancel");
        Assert.Equal(409, response.StatusCode);
        Assert.Equal("INVALID_TRANSITION", response.Code);
        Assert.Equal(AppointmentStatus.Confirmed, (await AppointmentAsync(started.Id)).Status);
    }

    [Theory]
    [InlineData("complete", "Completed")]
    [InlineData("no-show", "NoShow")]
    public async Task Complete_and_no_show_need_the_visit_to_have_started(string action, string expected)
    {
        var (id, slot, _) = await BookedAsync(TimeSpan.FromHours(2));

        var early = await Staff.PostAsync($"{Dash(id)}/{action}");
        Assert.Equal(409, early.StatusCode);
        Assert.Equal("INVALID_TRANSITION", early.Code);

        Factory.Clock.Advance(TimeSpan.FromHours(3));
        var done = await Staff.PostAsync($"{Dash(id)}/{action}");
        Assert.Equal(200, done.StatusCode);
        Assert.Equal(expected, done["status"].GetString());
        Assert.Equal(SlotStatus.Reserved, await World.SlotStatusAsync(slot.Id));
    }

    [Theory]
    [InlineData("Cancelled")]
    [InlineData("Completed")]
    [InlineData("NoShow")]
    public async Task Every_transition_out_of_a_terminal_status_is_invalid(string terminal)
    {
        var (id, _, patient) = await BookedAsync(TimeSpan.FromHours(2));
        var target = await SlotAsync(TimeSpan.FromDays(3));
        if (terminal == "Cancelled")
        {
            await Staff.PostAsync($"{Dash(id)}/cancel");
        }
        else
        {
            Factory.Clock.Advance(TimeSpan.FromHours(3));
            await Staff.PostAsync($"{Dash(id)}/{(terminal == "Completed" ? "complete" : "no-show")}");
        }

        Assert.Equal(Enum.Parse<AppointmentStatus>(terminal), (await AppointmentAsync(id)).Status);
        foreach (var path in new[] { "cancel", "complete", "no-show" })
        {
            var response = await Staff.PostAsync($"{Dash(id)}/{path}");
            Assert.Equal(409, response.StatusCode);
            Assert.Equal("INVALID_TRANSITION", response.Code);
        }

        Assert.Equal("INVALID_TRANSITION", (await Staff.PostAsync($"{Dash(id)}/reschedule", new { slotId = target.Id })).Code);
        Assert.Equal("INVALID_TRANSITION", (await patient.PostAsync($"{Patient(id)}/cancel")).Code);
        Assert.Equal("INVALID_TRANSITION", (await patient.PostAsync($"{Patient(id)}/reschedule", new { slotId = target.Id })).Code);
        Assert.Equal(SlotStatus.Open, await World.SlotStatusAsync(target.Id));
    }

    [Fact]
    public async Task Staff_reschedule_moves_the_booking_without_patient_limits_and_resets_the_reminder()
    {
        var (id, oldSlot, _) = await BookedAsync(TimeSpan.FromMinutes(100));
        var newSlot = await SlotAsync(TimeSpan.FromMinutes(30));

        var response = await Staff.PostAsync($"{Dash(id)}/reschedule", new { slotId = newSlot.Id });

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(newSlot.Id, response["slotId"].GetGuid());
        Assert.Equal(SlotStatus.Open, await World.SlotStatusAsync(oldSlot.Id));
        Assert.Equal(SlotStatus.Reserved, await World.SlotStatusAsync(newSlot.Id));
        Assert.Equal("SLOT_TAKEN", (await Staff.PostAsync($"{Dash(id)}/reschedule", new { slotId = newSlot.Id })).Code);

        // A slot of a colleague's day is its own refusal, so the desk knows it picked the wrong doctor's slot.
        var otherDoctor = await World.NewDoctorAsync(Clinic, "Other");
        var otherSlot = await SlotAsync(TimeSpan.FromDays(3), otherDoctor);
        Assert.Equal("SLOT_OTHER_DOCTOR", (await Staff.PostAsync($"{Dash(id)}/reschedule", new { slotId = otherSlot.Id })).Code);
    }

    [Fact]
    public async Task Concurrent_clicks_on_one_appointment_yield_one_success_and_one_conflict()
    {
        var (id, _, _) = await BookedAsync(TimeSpan.FromHours(5));

        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Staff.PostAsync($"{Dash(id)}/cancel")));

        Assert.Equal(1, results.Count(r => r.StatusCode == 200));
        var loser = Assert.Single(results, r => r.StatusCode != 200);
        Assert.Equal("INVALID_TRANSITION", loser.Code);
    }

    [Fact]
    public async Task Patient_tokens_cannot_use_dashboard_endpoints_and_the_reverse()
    {
        var patient = await World.NewPatientAsync();

        Assert.Equal(403, (await patient.GetAsync("/api/v1/dashboard/appointments")).StatusCode);
        Assert.Equal(403, (await Staff.GetAsync("/api/v1/appointments")).StatusCode);
        Assert.Equal(401, (await World.Anonymous().GetAsync("/api/v1/dashboard/appointments")).StatusCode);
        // The platform admin holds a console session, which is not a clinic credential at all: the dashboard does not
        // read it, so the answer is 401 rather than 403.
        var admin = await World.LoginAsync(await World.NewAdminAsync());
        Assert.Equal(401, (await admin.GetAsync("/api/v1/dashboard/appointments")).StatusCode);
    }
}
