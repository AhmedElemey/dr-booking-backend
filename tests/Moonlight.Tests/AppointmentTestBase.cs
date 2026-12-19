using Microsoft.EntityFrameworkCore;

using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Domain;

namespace Moonlight.Tests;

// One clinic with one published doctor (plus a service), a staff user and a doctor login, per test.
public abstract class AppointmentTestBase(PostgresFixture db, Dictionary<string, string?>? settings = null) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private readonly PostgresFixture _shared = db;
    private PostgresFixture? _own;
    protected static readonly TimeZoneInfo Cairo = ClinicTime.FindZone("Africa/Cairo");

    protected MoonlightApiFactory Factory { get; private set; } = null!;

    protected string ConnectionString { get; private set; } = "";

    // Tests that touch global state (the reminder job claims rows of every patient) get a database of their own per test.
    protected virtual bool IsolatedDatabase => false;

    // A test that fires many parallel requests needs a database (and so a pool) of its own, bigger than the shared default of 5.
    protected virtual int? MaxPoolSize => null;

    // Lets a test swap services (e.g. an HTTP handler) before the host starts.
    protected virtual Action<Microsoft.Extensions.DependencyInjection.IServiceCollection>? ConfigureServices => null;

    protected TestWorld World { get; private set; } = null!;

    protected Clinic Clinic { get; private set; } = null!;

    protected Doctor Doctor { get; private set; } = null!;

    protected Service Service { get; private set; } = null!;

    protected Session Staff { get; private set; } = null!;

    protected Session ClinicAdmin { get; private set; } = null!;

    protected Session DoctorSession { get; private set; } = null!;

    protected DateTime Now => Factory.Clock.UtcNow;

    // Tests that depend on the time of day override this to run on a fixed clock.
    protected virtual DateTimeOffset? PinnedNow => null;

    public virtual async Task InitializeAsync()
    {
        if (IsolatedDatabase || MaxPoolSize is not null)
        {
            _own = MaxPoolSize is { } size ? new PostgresFixture { MaxPoolSize = size } : new PostgresFixture();
            await _own.InitializeAsync();
        }

        ConnectionString = (_own ?? _shared).ConnectionString;
        Factory = new MoonlightApiFactory(ConnectionString, settings: settings, configureServices: ConfigureServices);
        if (PinnedNow is { } pinned)
        {
            Factory.Clock.Set(pinned);
        }

        World = new TestWorld(Factory);
        Clinic = await World.NewClinicAsync();
        Doctor = await World.NewDoctorAsync(Clinic);
        Service = await World.NewServiceAsync(Doctor);
        Staff = await World.LoginAsync(await World.NewStaffAsync(Clinic));
        ClinicAdmin = await World.LoginAsync(await World.NewStaffAsync(Clinic, isAdmin: true));
        DoctorSession = await World.LoginAsync((await World.WithDbAsync(d => d.Users.FindAsync(Doctor.UserId).AsTask()))!);
        // The host started before this clinic and its dentist existed, and the dental switches follow the clinic's specialty.
        await Factory.Services.GetRequiredService<Moonlight.Api.Features.Flags.ClinicFeatureOverrides>().RefreshAsync();
    }

    public async Task DisposeAsync()
    {
        await Factory.DisposeAsync();
        if (_own is not null)
        {
            await _own.DisposeAsync();
        }
    }

    // The desk opens a visit on the day of the appointment and no more than an hour before its slot, so a test that
    // opens one moves the clock into that window first.
    protected void OpenTheVisit(Slot slot, int minutesBefore = 30) =>
        Factory.Clock.Advance(slot.StartsAt.AddMinutes(-minutesBefore) - Now);

    // A visit the desk is collecting for. Cash is only recorded once the patient is in the clinic, so a test that wants
    // a paid visit marks it arrived first. It stays open: closing it is a different report and a different refund.
    protected Task ArrivedAsync(Guid id) =>
        World.WithDbAsync(async d =>
        {
            var appointment = await d.Appointments.FirstAsync(a => a.Id == id);
            appointment.Status = AppointmentStatus.CheckedIn;
            appointment.CheckedInAt = Now;
            await d.SaveChangesAsync();
            return true;
        });

    protected Task<Slot> SlotAsync(TimeSpan fromNow, Doctor? doctor = null, int minutes = 30) =>
        World.NewSlotAsync(doctor ?? Doctor, fromNow, minutes);

    // A slot at a clinic-local wall-clock time on a given day offset from today (so "same day" is unambiguous).
    protected Task<Slot> LocalSlotAsync(int dayOffset, int hour, Doctor? doctor = null)
    {
        var day = ClinicTime.LocalDate(Now, Cairo).AddDays(dayOffset);
        Assert.True(ClinicTime.TryLocalToUtc(day.ToDateTime(new TimeOnly(hour, 0)), Cairo, out var start));
        return World.NewSlotAtAsync(doctor ?? Doctor, start);
    }

    protected async Task<Appointment> AppointmentAsync(Guid id) =>
        await World.WithDbAsync(d => d.Appointments.AsNoTracking().FirstAsync(a => a.Id == id));

    protected static string Patient(Guid id) => $"/api/v1/appointments/{id}";

    protected static string Dash(Guid id) => $"/api/v1/dashboard/appointments/{id}";

    protected async Task<Guid> RegisterDeviceAsync(Session patient, string? token = null)
    {
        var response = await patient.PutAsync("/api/v1/me/device-tokens", new { token = token ?? "token-" + Guid.NewGuid(), platform = "android" });
        Assert.Equal(200, response.StatusCode);
        return response["id"].GetGuid();
    }
}
