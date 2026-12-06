using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Flags;

/// <summary>
/// The clinic a patient belongs to for feature purposes: the one that last saw
/// them. A patient's token carries no clinic, so this is the only answer the
/// deployment can give for them; a patient with no visit has none, and the
/// deployment value answers instead.
/// </summary>
public static class PatientClinic
{
    public static Task<Guid?> OfAsync(MoonlightDbContext db, Guid patientUserId, CancellationToken ct) =>
        db.Appointments.AsNoTracking()
            .Where(a => a.PatientUserId == patientUserId && a.Slot != null)
            .OrderByDescending(a => a.Slot!.StartsAt)
            .Select(a => (Guid?)a.Slot!.ClinicId)
            .FirstOrDefaultAsync(ct);
}
