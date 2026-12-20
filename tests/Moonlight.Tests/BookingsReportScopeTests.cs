using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The bookings report's scope (Ahmed, Dec 20, 2026): a doctor reads his own bookings, the clinic admin and the desk
// read the whole clinic, and a doctor asking for another doctor is refused rather than answered with an empty report.
public sealed class BookingsReportScopeTests(PostgresFixture db) : Phase2TestBase(db)
{
    private string Range()
    {
        var today = ClinicTime.LocalDate(Now, Cairo);
        return $"from={today:yyyy-MM-dd}&to={today.AddDays(3):yyyy-MM-dd}";
    }

    [Fact]
    public async Task A_doctor_reads_only_his_own_bookings()
    {
        Enable(FeatureKeys.Reports);
        var colleague = await World.NewDoctorAsync(Clinic, "Colleague");
        await World.BookAsync(await World.NewPatientAsync(), await SlotAsync(TimeSpan.FromDays(1)));
        await World.BookAsync(await World.NewPatientAsync(), await SlotAsync(TimeSpan.FromDays(1), colleague));

        var report = await DoctorSession.GetAsync($"/api/v1/dashboard/reports/bookings?{Range()}");
        Assert.Equal(200, report.StatusCode);
        Assert.Equal(1, report["totals"].GetProperty("booked").GetInt32());
        var byDoctor = report["byDoctor"].EnumerateArray().ToList();
        Assert.Single(byDoctor);
        Assert.Equal(Doctor.Id, byDoctor[0].GetProperty("doctorId").GetGuid());

        // Asking for himself is the same report; asking for the colleague is refused, not answered with zeros.
        Assert.Equal(200, (await DoctorSession.GetAsync($"/api/v1/dashboard/reports/bookings?doctorId={Doctor.Id}&{Range()}")).StatusCode);
        Assert.Equal(403, (await DoctorSession.GetAsync($"/api/v1/dashboard/reports/bookings?doctorId={colleague.Id}&{Range()}")).StatusCode);
    }

    [Fact]
    public async Task The_desk_and_the_admin_read_the_whole_clinic()
    {
        Enable(FeatureKeys.Reports);
        var colleague = await World.NewDoctorAsync(Clinic, "Colleague");
        await World.BookAsync(await World.NewPatientAsync(), await SlotAsync(TimeSpan.FromDays(1)));
        await World.BookAsync(await World.NewPatientAsync(), await SlotAsync(TimeSpan.FromDays(1), colleague));

        foreach (var session in new[] { Staff, ClinicAdmin })
        {
            var report = await session.GetAsync($"/api/v1/dashboard/reports/bookings?{Range()}");
            Assert.Equal(200, report.StatusCode);
            Assert.Equal(2, report["totals"].GetProperty("booked").GetInt32());
            Assert.Equal(2, report["byDoctor"].EnumerateArray().Count());
        }

        // Naming one doctor narrows it for them, the way the screen's filter does.
        var one = await Staff.GetAsync($"/api/v1/dashboard/reports/bookings?doctorId={colleague.Id}&{Range()}");
        Assert.Equal(1, one["totals"].GetProperty("booked").GetInt32());
    }
}
