using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Promotions;
using Moonlight.Api.Features.Team;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Me;

// Retained clinic visit rows have to reference a user. An inactive, per-clinic synthetic reference is not a login:
// the random key is not a valid phone number, the real user is deleted, and different clinics cannot correlate it.
public static class DeletedPatientHistory
{
    public const string NoticeAction = "patientAccountDeleted";
    public const string NoticeEntity = "appointment";

    public static bool IsAnonymous(User user) => !user.IsActive && user.Phone.StartsWith('~');

    public static async Task DetachAsync(MoonlightDbContext db, CouponService coupons, Guid id, DateTime now, CancellationToken ct)
    {
        var rows = await db.Appointments.IgnoreQueryFilters().Include(a => a.Slot)
            .Where(a => a.PatientUserId == id || a.CreatedByUserId == id)
            .OrderBy(a => a.ClinicId).ThenBy(a => a.Id).ToListAsync(ct);
        if (rows.Count == 0)
        {
            return;
        }

        var ids = rows.Select(a => a.Id).ToArray();
        // Free text can contain diagnoses, names and phone numbers. Do not destroy it or claim it is anonymized.
        // Family, payment, insurance and video rows may require someone with the right policy or provider access.
        if (rows.Any(a => a.PatientUserId != id || a.Slot is null || a.FamilyMemberId != null
                || a.Mode != AppointmentMode.InPerson || a.InsuranceProviderId != null || a.InsuranceMemberNumber != null
                || a.InsuranceNote != null || a.InsuranceStatus != null || !string.IsNullOrWhiteSpace(a.PatientNote)
                || !string.IsNullOrWhiteSpace(a.CancelReason) || a.Status is AppointmentStatus.CheckedIn or AppointmentStatus.InProgress
                || (a.Slot.StartsAt <= now && a.Slot.EndsAt > now && a.Status is AppointmentStatus.Pending or AppointmentStatus.Confirmed))
            || await db.Payments.IgnoreQueryFilters().AnyAsync(p => ids.Contains(p.AppointmentId), ct)
            || await db.Reviews.IgnoreQueryFilters().AnyAsync(r => r.PatientUserId == id || ids.Contains(r.AppointmentId), ct))
        {
            throw new ApiException(ErrorCodes.AccountDeleteRequiresSupport);
        }

        var redemptions = await db.CouponRedemptions.IgnoreQueryFilters().Where(r => r.PatientUserId == id).ToListAsync(ct);
        if (redemptions.Any(r => !ids.Contains(r.AppointmentId)))
        {
            throw new ApiException(ErrorCodes.AccountDeleteRequiresSupport);
        }

        foreach (var clinic in rows.GroupBy(a => a.ClinicId))
        {
            var alias = new User
            {
                Phone = "~" + Guid.NewGuid().ToString("N")[..19],
                Role = UserRole.Patient,
                IsActive = false,
                WhatsAppOptIn = false,
                MarketingOptIn = false,
                CreatedAt = now,
            };
            db.Users.Add(alias);
            // Save the principal before changing the creator's scalar FK (it has no navigation property).
            await db.SaveChangesAsync(ct);
            foreach (var appointment in clinic)
            {
                appointment.PatientUserId = alias.Id;
                appointment.Patient = alias;
                if (appointment.CreatedByUserId == id)
                {
                    appointment.CreatedByUserId = alias.Id;
                }

                if (appointment.Slot!.StartsAt > now && appointment.Status is AppointmentStatus.Pending or AppointmentStatus.Confirmed)
                {
                    var oldStatus = appointment.Status;
                    appointment.Status = AppointmentStatus.Cancelled;
                    appointment.CancelledBy = CancelledBy.Patient;
                    appointment.UpdatedAt = now;
                    if (appointment.Slot.Status == SlotStatus.Reserved)
                    {
                        appointment.Slot.Status = SlotStatus.Open;
                    }

                    await coupons.ReleaseAsync(appointment.Id, ct);
                    db.ClinicAuditLog.Add(ClinicAudit.Record(clinic.Key, alias.Id, NoticeEntity, appointment.Id, NoticeAction, now,
                        before: new { Status = oldStatus.ToString() },
                        after: new { Status = "Cancelled" }));
                }
                else
                {
                    foreach (var redemption in redemptions.Where(r => r.AppointmentId == appointment.Id))
                    {
                        redemption.PatientUserId = alias.Id;
                    }
                }
            }

            await db.SaveChangesAsync(ct);
        }
    }
}
