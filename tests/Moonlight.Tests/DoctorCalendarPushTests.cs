using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Calendar;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Tests;

// The calendar writes a booking makes (F14.2). A booking, a move and a cancellation each queue one row and never call
// Google in the request; the pusher sends it. The event carries the clinic, the time and the place and nothing a patient
// wrote, which is asserted here against the exact draft that reached the fake client.
public class DoctorCalendarPushTests(PostgresFixture db) : Phase2TestBase(db, CalendarSettings)
{
    private static readonly Dictionary<string, string?> CalendarSettings = new()
    {
        ["Calendar:ClientId"] = "test-client",
        ["Calendar:ClientSecret"] = "test-secret",
        ["Calendar:RedirectUri"] = "https://api.test/api/v1/dashboard/calendar/callback",
    };

    private readonly FakeGoogleCalendarClient _google = new();

    protected override Action<IServiceCollection>? ConfigureServices => services =>
    {
        services.RemoveAll<IGoogleCalendarClient>();
        services.AddSingleton<IGoogleCalendarClient>(_google);
    };

    // A connection the doctor already made, without walking the OAuth flow again: F14.1's tests cover that.
    private async Task ConnectAsync()
    {
        var protector = Factory.Services.GetRequiredService<CalendarSecretProtector>();
        await World.WithDbAsync(async d =>
        {
            d.DoctorCalendarConnections.Add(new DoctorCalendarConnection
            {
                ClinicId = Clinic.Id,
                DoctorId = Doctor.Id,
                GoogleSubject = "google-subject-1",
                EncryptedRefreshToken = protector.Protect("refresh-token-1"),
                CreatedAt = Now,
                UpdatedAt = Now,
            });
            await d.SaveChangesAsync();
            return 0;
        });
    }

    // One push, in one scope: the row has to belong to the context that saves it. The row is picked by appointment,
    // because the database is shared by every test in this class and another test's rows are still there.
    private async Task PushAsync(Guid appointmentId)
    {
        using var scope = Factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<MoonlightDbContext>();
        var queue = scope.ServiceProvider.GetRequiredService<DoctorCalendarQueue>();
        var row = await context.DoctorCalendarOutbox
            .FirstAsync(r => r.ClinicId == Clinic.Id && r.AppointmentId == appointmentId && r.SentAt == null);
        await queue.PushAsync(row, default);
    }

    private Task<List<DoctorCalendarOutbox>> OutboxAsync(Guid appointmentId) =>
        World.WithDbAsync(d => d.DoctorCalendarOutbox.AsNoTracking()
            .Where(r => r.ClinicId == Clinic.Id && r.AppointmentId == appointmentId)
            .OrderBy(r => r.CreatedAt)
            .ToListAsync());

    [Fact]
    public async Task A_booking_queues_one_write_and_the_event_carries_nothing_the_patient_wrote()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();

        // A booking for a family member, with a note: every field a patient can fill in is set, so the assertion below
        // has something real to look for in the event that reaches Google.
        var patient = await World.NewPatientAsync();
        var member = await World.WithDbAsync(async d =>
        {
            var created = new FamilyMember
            {
                OwnerUserId = patient.User!.Id,
                FullName = "سلمى عبد الله 4471",
                Relation = FamilyRelation.Child,
                CreatedAt = Now,
            };
            d.FamilyMembers.Add(created);
            await d.SaveChangesAsync();
            return created;
        });
        const string note = "ملاحظة سرية 9021";

        var slot = await SlotAsync(TimeSpan.FromHours(3));
        var booking = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id, familyMemberId = member.Id, patientNote = note });
        Assert.Equal(201, booking.StatusCode);
        var booked = booking.Id;

        // The booking itself never calls Google: one row waits, and the fake has seen nothing.
        var row = Assert.Single(await OutboxAsync(booked));
        Assert.Equal(DoctorCalendarEventKind.Upsert, row.Kind);
        Assert.Equal(booked, row.AppointmentId);
        Assert.Empty(_google.Created);

        await PushAsync(booked);

        var draft = Assert.Single(_google.Created);
        Assert.Equal(Clinic.NameAr, draft.Summary);
        Assert.Equal(Clinic.AddressAr, draft.Location);
        Assert.Equal("", draft.Description);

        // The privacy assertion, over every field the booking carries: the patient's name and phone, the family member,
        // the service and the note are all absent from the event that reached Google.
        var body = $"{draft.Summary}|{draft.Location}|{draft.Description}|{draft.StartsAt:o}|{draft.EndsAt:o}";
        Assert.DoesNotContain(patient.User!.Phone, body);
        Assert.DoesNotContain(patient.User.FullName ?? "no-name-on-this-account", body);
        Assert.DoesNotContain(member.FullName, body);
        Assert.DoesNotContain(note, body);
        Assert.DoesNotContain(Service.NameAr, body);
        Assert.DoesNotContain(Service.NameEn, body);

        var sent = Assert.Single(await OutboxAsync(booked));
        Assert.NotNull(sent.SentAt);
        Assert.Equal("event-1", sent.EventId);
        Assert.Equal(new[] { "Dr-booking - " + Clinic.NameAr }, _google.Calendars);
    }

    [Fact]
    public async Task A_move_patches_the_same_event_instead_of_adding_a_second()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();

        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(3));
        var id = await World.BookAsync(patient, slot);
        await PushAsync(id);

        var later = await SlotAsync(TimeSpan.FromHours(6));
        var moved = await Staff.PostAsync($"/api/v1/dashboard/appointments/{id}/reschedule", new { slotId = later.Id });
        Assert.Equal(200, moved.StatusCode);
        await PushAsync(id);

        Assert.Single(_google.Created);
        var updated = Assert.Single(_google.Updated);
        Assert.Equal("event-1", updated.EventId);
    }

    [Fact]
    public async Task A_cancel_deletes_the_event()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();

        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(3));
        var id = await World.BookAsync(patient, slot);
        await PushAsync(id);

        var cancelled = await Staff.PostAsync($"/api/v1/dashboard/appointments/{id}/cancel");
        Assert.Equal(200, cancelled.StatusCode);
        await PushAsync(id);

        Assert.Equal(["event-1"], _google.Deleted);
    }

    [Fact]
    public async Task Editing_a_cancelled_visit_queues_no_second_delete()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();

        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(3));
        var id = await World.BookAsync(patient, slot);
        await PushAsync(id);

        Assert.Equal(200, (await Staff.PostAsync($"/api/v1/dashboard/appointments/{id}/cancel")).StatusCode);
        await PushAsync(id);
        Assert.Equal(["event-1"], _google.Deleted);

        // A later edit of the cancelled visit - here a note, which is what a refund flag or a comment looks like to
        // the save hook - must not queue a second Delete.
        await World.WithDbAsync(async d =>
        {
            var visit = await d.Appointments.FirstAsync(a => a.Id == id);
            visit.PatientNote = "ملاحظة بعد الإلغاء";
            await d.SaveChangesAsync();
            return 0;
        });

        var rows = await OutboxAsync(id);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.NotNull(row.SentAt));
        Assert.Single(_google.Deleted);
    }

    [Fact]
    public async Task A_google_outage_never_fails_the_booking_and_the_row_waits_for_its_next_try()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();
        _google.FailWrites = true;

        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(3));
        var booked = await World.BookAsync(patient, slot);
        Assert.NotEqual(Guid.Empty, booked);

        await PushAsync(booked);

        var row = Assert.Single(await OutboxAsync(booked));
        Assert.Null(row.SentAt);
        Assert.Equal(1, row.Attempts);
        Assert.True(row.NextAttemptAt > Now);
        Assert.False(string.IsNullOrWhiteSpace(row.LastError));
    }

    [Fact]
    public async Task A_revoked_grant_breaks_the_connection_and_drops_the_row()
    {
        Enable(FeatureKeys.DoctorCalendarSync);
        await ConnectAsync();
        _google.GrantGone = true;

        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(3));
        var id = await World.BookAsync(patient, slot);
        await PushAsync(id);

        var connection = await World.WithDbAsync(d => d.DoctorCalendarConnections.AsNoTracking()
            .FirstAsync(c => c.ClinicId == Clinic.Id && c.DoctorId == Doctor.Id));
        Assert.False(connection.SyncEnabled);
        Assert.False(string.IsNullOrWhiteSpace(connection.LastError));
        Assert.Empty(await OutboxAsync(id));
    }
}
