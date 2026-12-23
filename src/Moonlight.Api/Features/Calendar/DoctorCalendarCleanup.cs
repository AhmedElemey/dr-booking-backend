using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Calendar;

/// <summary>
/// Takes a doctor's calendar connection away when he stops being reachable as that doctor: he leaves the clinic's team,
/// or his account goes. A doctor row is kept when his membership is removed, so no cascade reaches this table, and the
/// grant at Google would otherwise stay alive with nothing left that uses it.
/// Best effort by contract: the caller's own change goes through whatever happens here, and a refusal from Google is
/// logged without the token and does not keep the row.
/// </summary>
public static class DoctorCalendarCleanup
{
    public static async Task RemoveAsync(
        MoonlightDbContext db,
        CalendarSecretProtector protector,
        IGoogleCalendarClient google,
        ILogger logger,
        Guid doctorId,
        Guid clinicId,
        CancellationToken ct)
    {
        var rows = await db.DoctorCalendarConnections.IgnoreQueryFilters()
            .Where(c => c.DoctorId == doctorId && c.ClinicId == clinicId)
            .ToListAsync(ct);
        foreach (var row in rows)
        {
            if (protector.TryUnprotect(row.EncryptedRefreshToken, out var refresh))
            {
                try
                {
                    await google.RevokeAsync(refresh, ct);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "The calendar grant for doctor {DoctorId} could not be revoked at Google; the connection is removed anyway.", doctorId);
                }
            }

            db.DoctorCalendarConnections.Remove(row);
        }
    }
}
