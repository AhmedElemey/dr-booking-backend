using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Flags;

/// <summary>
/// The clinic a patient belongs to for feature purposes: the one that last saw
/// them, or the one that wrote their medical record when no visit is left to
/// ask. A patient's token carries no clinic, so this is the only answer the
/// deployment can give for them; a patient with neither has none, and the
/// deployment value answers instead.
/// </summary>
public static class PatientClinic
{
    public static async Task<Guid?> OfAsync(MoonlightDbContext db, Guid patientUserId, CancellationToken ct)
    {
        var visited = await db.Appointments.AsNoTracking()
            .Where(a => a.PatientUserId == patientUserId && a.Slot != null)
            .OrderByDescending(a => a.Slot!.StartsAt)
            .Select(a => (Guid?)a.Slot!.ClinicId)
            .FirstOrDefaultAsync(ct);
        if (visited is { } clinicId)
        {
            return clinicId;
        }

        // A visit keeps its slot only while the slot exists: once it is gone the
        // patient looks like they were never seen, and the switches fell back to
        // the deployment value while their records were served from the clinic
        // that wrote them. The record is the same evidence the records endpoint
        // answers from, so it decides here too.
        return await db.PatientRecordEntries.AsNoTracking()
            .Where(r => r.PatientUserId == patientUserId)
            .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
            .Select(r => (Guid?)r.ClinicId)
            .FirstOrDefaultAsync(ct);
    }
}
