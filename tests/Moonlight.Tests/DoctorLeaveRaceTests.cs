using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Doctor leave entered and cancelled by two screens at the same moment. Without a lock both requests read the table
// before either writes: two overlapping leaves land for the same doctor, or the same leave is cancelled twice. Each
// write takes the row it has to agree about for the length of its transaction, so the loser waits and is refused
// (Ahmed, Dec 21, 2026).
public class DoctorLeaveRaceTests(PostgresFixture db) : Phase2TestBase(db)
{
    // Five requests in flight at once need a pool of their own, the way the booking races do.
    protected override int? MaxPoolSize => 25;

    private string Leaves(Guid doctorId) => $"/api/v1/dashboard/doctors/{doctorId}/leaves";

    private Task<Resp> LeaveAsync(Session session, Guid doctorId, DateOnly from, DateOnly to, string? reason = "إجازة سنوية") =>
        session.PostAsync(Leaves(doctorId), new
        {
            fromDate = from.ToString("yyyy-MM-dd"),
            toDate = to.ToString("yyyy-MM-dd"),
            reason,
        });

    private DateOnly Day(int offset) => ClinicTime.LocalDate(Now, Cairo).AddDays(offset);

    private Task<List<DoctorLeave>> LeavesAsync(Guid doctorId) =>
        World.WithDbAsync(d => d.DoctorLeaves.AsNoTracking().Where(l => l.DoctorId == doctorId).OrderBy(l => l.FromDate).ToListAsync());

    [Fact]
    public async Task Overlapping_leaves_entered_at_the_same_moment_land_once()
    {
        Enable(FeatureKeys.DoctorLeave);
        var from = Day(3);
        var to = Day(5);

        // Five admins block out the same days at the same moment, all five asking for the same range: whichever call wins
        // the lock the row it stores is that range, so the assertion below names it exactly and the four losers have to
        // see the winner's leave and answer 409 (Ahmed, Dec 21, 2026).
        var results = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => Task.Run(() => LeaveAsync(ClinicAdmin, Doctor.Id, from, to))));

        Assert.Equal(1, results.Count(r => r.StatusCode == 201));
        var refused = results.Where(r => r.StatusCode != 201).ToList();
        Assert.Equal(4, refused.Count);
        Assert.All(refused, r =>
        {
            Assert.Equal(409, r.StatusCode);
            Assert.Equal("LEAVE_OVERLAP", r.Code);
        });

        // One leave, not two over the same days.
        var rows = await LeavesAsync(Doctor.Id);
        var row = Assert.Single(rows);
        Assert.Equal(from, row.FromDate);
        Assert.Equal(to, row.ToDate);
        Assert.Null(row.CancelledAt);
    }

    [Fact]
    public async Task Cancelling_the_same_leave_at_the_same_moment_cancels_it_once()
    {
        Enable(FeatureKeys.DoctorLeave);
        var from = Day(3);
        var created = await LeaveAsync(ClinicAdmin, Doctor.Id, from, Day(4));
        Assert.Equal(201, created.StatusCode);
        var leaveId = created.Id;

        var results = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => Task.Run(() => ClinicAdmin.PostAsync($"{Leaves(Doctor.Id)}/{leaveId}/cancel", new { note = "رجع بدري" }))));

        // Exactly one call cancels it; the rest find it already cancelled (409) or, reading after the fact, nothing (404).
        Assert.Single(results, r => r.StatusCode == 200);
        Assert.All(results.Where(r => r.StatusCode != 200), r => Assert.Contains(r.StatusCode, new[] { 404, 409 }));

        var row = Assert.Single(await LeavesAsync(Doctor.Id));
        Assert.NotNull(row.CancelledAt);
        Assert.Equal("رجع بدري", row.CancelNote);

        // One cancellation in the clinic's audit log, not five.
        var audit = await World.WithDbAsync(d => d.ClinicAuditLog.AsNoTracking()
            .Where(a => a.ClinicId == Clinic.Id && a.Entity == "doctorLeave" && a.EntityId == leaveId && a.Action == "doctorLeave.cancelled")
            .ToListAsync());
        Assert.Single(audit);
    }

    [Fact]
    public async Task Leaves_that_do_not_touch_both_land_at_the_same_moment()
    {
        Enable(FeatureKeys.DoctorLeave);
        var from = Day(3);

        // The lock is the doctor's row, not the whole table: two leaves with a gap between them are both fine.
        var results = await Task.WhenAll(
            Task.Run(() => LeaveAsync(ClinicAdmin, Doctor.Id, from, from.AddDays(1))),
            Task.Run(() => LeaveAsync(ClinicAdmin, Doctor.Id, from.AddDays(2), from.AddDays(3))));

        Assert.All(results, r => Assert.Equal(201, r.StatusCode));
        var rows = await LeavesAsync(Doctor.Id);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Null(r.CancelledAt));
    }
}
