using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Auth;

public static class UserScope
{
    // Doctors and staff carry clinicId (and doctors doctorId) in their token; everyone else carries neither.
    public static async Task<(Guid? ClinicId, Guid? DoctorId)> LoadAsync(this MoonlightDbContext db, User user, CancellationToken ct)
    {
        var (clinicId, doctorId, _) = await db.LoadScopeAsync(user, ct);
        return (clinicId, doctorId);
    }

    // The full scope triple: LoadScopeAsync adds whether a staff member is a clinic admin (the membership says so).
    public static async Task<(Guid? ClinicId, Guid? DoctorId, bool IsClinicAdmin)> LoadScopeAsync(this MoonlightDbContext db, User user, CancellationToken ct) =>
        await db.LoadScopeAsync(user, null, ct);

    /// <summary>
    /// The scope of one membership. A person who holds more than one passes the clinic they chose; without a choice the
    /// earliest membership answers, so a single-clinic account behaves exactly as before.
    /// </summary>
    public static async Task<(Guid? ClinicId, Guid? DoctorId, bool IsClinicAdmin)> LoadScopeAsync(this MoonlightDbContext db, User user, Guid? clinicId, CancellationToken ct)
    {
        if (user.Role is not (UserRole.Doctor or UserRole.ClinicStaff))
        {
            return (null, null, false);
        }

        var memberships = db.Memberships.Where(m => m.UserId == user.Id);
        if (clinicId is { } chosen)
        {
            memberships = memberships.Where(m => m.ClinicId == chosen);
        }

        var membership = await memberships.OrderBy(m => m.CreatedAt).ThenBy(m => m.Id)
            .Select(m => new { m.ClinicId, m.Role, m.IsClinicAdmin })
            .FirstOrDefaultAsync(ct);
        if (membership is null)
        {
            return (null, null, false);
        }

        if (membership.Role != UserRole.Doctor)
        {
            return (membership.ClinicId, null, membership.IsClinicAdmin);
        }

        // The doctor profile of this clinic: one doctor row per clinic, so the token's doctorId belongs to the clinic's scope.
        // The clinic filter is off here: the request may still be scoped to the clinic the caller is switching away from.
        var doctorId = await db.Doctors.IgnoreQueryFilters()
            .Where(d => d.UserId == user.Id && d.ClinicId == membership.ClinicId)
            .Select(d => (Guid?)d.Id).FirstOrDefaultAsync(ct);
        // The admin flag is the membership's, whatever its role: a doctor who owns the clinic administers it too.
        return (membership.ClinicId, doctorId, membership.IsClinicAdmin);
    }

    /// <summary>
    /// Whether this person is a clinic admin of this clinic. The membership row is the only source: the older
    /// ClinicStaff.IsAdmin copy is still written for the rows that predate memberships and is read by nothing here.
    /// </summary>
    public static Task<bool> IsClinicAdminAsync(this MoonlightDbContext db, Guid userId, Guid clinicId, CancellationToken ct) =>
        db.Memberships.AsNoTracking().AnyAsync(m => m.UserId == userId && m.ClinicId == clinicId && m.IsClinicAdmin, ct);

    public static async Task<UserDto> ToDtoAsync(this MoonlightDbContext db, User user, CancellationToken ct) =>
        await db.ToDtoAsync(user, SessionKind.Account, ct);

    /// <summary>
    /// The caller's own row as the session sees it: a patient session answers with role Patient and no clinic at all, so a
    /// doctor's phone that is also a patient's phone never shows clinic scope in the app (CS0, Dec 28, 2026).
    /// </summary>
    public static async Task<UserDto> ToDtoAsync(this MoonlightDbContext db, User user, SessionKind kind, CancellationToken ct)
    {
        if (kind == SessionKind.Patient)
        {
            return new UserDto(user.Id, user.Phone, user.FullName, UserRole.Patient, user.PreferredLanguage, null, null, false, user.WhatsAppOptIn, user.MarketingOptIn, user.GovernorateId, user.CityId);
        }

        var (clinicId, doctorId, isClinicAdmin) = await db.LoadScopeAsync(user, ct);
        return new UserDto(user.Id, user.Phone, user.FullName, user.Role, user.PreferredLanguage, clinicId, doctorId, isClinicAdmin, user.WhatsAppOptIn, user.MarketingOptIn, user.GovernorateId, user.CityId);
    }
}
