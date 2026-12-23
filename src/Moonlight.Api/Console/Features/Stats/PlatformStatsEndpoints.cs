using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Console.Features.Stats;

/// <summary>
/// The platform's totals over a range of Cairo days. Counts only: no id, no phone, no name of any patient.
/// <c>ClinicsWithBookings</c> is the number of clinics that had at least one booking <em>created</em> in the range, not
/// the number of active clinics on the platform. <c>PublishedDoctorsNow</c> is a count taken now and is not bound by
/// the range at all: it is how many doctors are published today.
/// </summary>
public sealed record PlatformStatsTotalsDto(
    int BookingsCreated,
    int Completed,
    int CancelledByPatient,
    int CancelledByClinic,
    int NoShow,
    decimal NoShowRate,
    int ClinicsWithBookings,
    int NewPatients,
    int PublishedDoctorsNow);

/// <summary>One clinic's row under the totals: its name and the same counts, still nothing about a patient.</summary>
public sealed record ClinicStatsDto(
    Guid ClinicId,
    string NameAr,
    string NameEn,
    int BookingsCreated,
    int Completed,
    int CancelledByPatient,
    int CancelledByClinic,
    int NoShow,
    decimal NoShowRate);

/// <summary>The platform's numbers for the console (F11): totals, and a row per clinic that had a booking in the range.</summary>
public sealed record PlatformStatsDto(
    string From,
    string To,
    PlatformStatsTotalsDto Totals,
    IReadOnlyList<ClinicStatsDto> Clinics);

/// <summary>
/// The platform's own numbers, for the console only (F11, platform admin). Every figure counts the appointments
/// <em>created</em> inside the range, by the state each one is in today, so the parts add up to the whole and one
/// booking is never counted twice. The range is a range of Cairo days, which is the day the platform's clinics live in.
/// Aggregate counts and clinic names only: nothing here can name a patient, and a field that could would have to be a
/// deliberate change to this file and to the schema test that pins it.
/// </summary>
public static class PlatformStatsEndpoints
{
    public const int DefaultDays = 30;

    /// <summary>The longest range one request may ask for, in days.</summary>
    public const int MaxRangeDays = 366;

    public static void MapPlatformStats(this RouteGroupBuilder api) =>
        api.MapGet("stats", async (DateOnly? from, DateOnly? to, MoonlightDbContext db, TimeProvider clock, CancellationToken ct) =>
        {
            var zone = ClinicTime.FindZone(Clinic.DefaultTimezone);
            var end = to ?? ClinicTime.LocalDate(clock.GetUtcNow().UtcDateTime, zone);
            var start = from ?? end.AddDays(-(DefaultDays - 1));
            if (start > end)
            {
                throw ApiException.Validation("from", "from must be on or before to.");
            }

            // A range is a window over the appointments table, and the table only grows: an unbounded one would ask the
            // database for every booking the platform ever took. 366 days covers a year and a leap year.
            if (end.DayNumber - start.DayNumber + 1 > MaxRangeDays)
            {
                throw new ApiException(ErrorCodes.StatsRangeTooLong, extensions: new Dictionary<string, object?> { ["field"] = "from" });
            }

            var (windowStart, windowEnd) = ClinicTime.DayRangeUtc(start, end, zone);

            // One GROUP BY, so the counting happens in Postgres: only one row per clinic crosses the wire, whatever the
            // range holds. A cancelled visit with no recorded side counts as the clinic's, as it always has.
            var counts = await db.Appointments.AsNoTracking()
                .Where(a => a.CreatedAt >= windowStart && a.CreatedAt < windowEnd)
                .GroupBy(a => a.ClinicId)
                .Select(group => new
                {
                    ClinicId = group.Key,
                    Created = group.Count(),
                    Completed = group.Count(a => a.Status == AppointmentStatus.Completed),
                    CancelledByPatient = group.Count(a => a.Status == AppointmentStatus.Cancelled && a.CancelledBy == CancelledBy.Patient),
                    CancelledByClinic = group.Count(a => a.Status == AppointmentStatus.Cancelled && a.CancelledBy != CancelledBy.Patient),
                    NoShow = group.Count(a => a.Status == AppointmentStatus.NoShow),
                })
                .ToListAsync(ct);

            var clinics = await db.Clinics.AsNoTracking()
                .Select(c => new { c.Id, c.NameAr, c.NameEn })
                .ToDictionaryAsync(c => c.Id, ct);

            var rows = counts
                .Where(count => clinics.ContainsKey(count.ClinicId))
                .Select(count => new ClinicStatsDto(
                    count.ClinicId,
                    clinics[count.ClinicId].NameAr,
                    clinics[count.ClinicId].NameEn,
                    count.Created,
                    count.Completed,
                    count.CancelledByPatient,
                    count.CancelledByClinic,
                    count.NoShow,
                    Rate(count.NoShow, count.Completed)))
                .OrderBy(row => row.NameEn, StringComparer.OrdinalIgnoreCase)
                .ThenBy(row => row.ClinicId)
                .ToList();

            var completed = rows.Sum(row => row.Completed);
            var noShow = rows.Sum(row => row.NoShow);

            var totals = new PlatformStatsTotalsDto(
                rows.Sum(row => row.BookingsCreated),
                completed,
                rows.Sum(row => row.CancelledByPatient),
                rows.Sum(row => row.CancelledByClinic),
                noShow,
                Rate(noShow, completed),
                rows.Count,
                await db.Users.AsNoTracking().CountAsync(u => u.Role == UserRole.Patient && u.CreatedAt >= windowStart && u.CreatedAt < windowEnd, ct),
                await db.Doctors.AsNoTracking().CountAsync(d => d.IsPublished, ct));

            return new PlatformStatsDto(Day(start), Day(end), totals, rows);
        })
        .WithTags("Stats");

    // No-show as a share of the visits that were decided: a no-show over the completed visits plus the no-shows. A
    // range with neither answers 0, not an error and not a division.
    private static decimal Rate(int noShow, int completed) =>
        noShow + completed == 0 ? 0m : Math.Round(noShow / (decimal)(noShow + completed), 4);

    private static string Day(DateOnly date) => date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
}
