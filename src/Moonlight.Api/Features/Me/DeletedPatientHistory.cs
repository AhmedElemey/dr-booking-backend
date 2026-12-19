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

    // A booking that has not started yet, still Pending or Confirmed, is the one this deletion cancels. The preflight
    // check and the cancellation have to agree on which bookings those are, so both ask this.
    private static bool CancelledByDeletion(Appointment appointment, DateTime now) =>
        appointment.Slot is { } slot
        && slot.StartsAt > now
        && appointment.Status is AppointmentStatus.Pending or AppointmentStatus.Confirmed;

    public static async Task DetachAsync(MoonlightDbContext db, CouponService coupons, Guid id, string phone, DateTime now, CancellationToken ct)
    {
        var rows = await db.Appointments.IgnoreQueryFilters().Include(a => a.Slot)
            .Where(a => a.PatientUserId == id || a.CreatedByUserId == id)
            .OrderBy(a => a.ClinicId).ThenBy(a => a.Id).ToListAsync(ct);
        // Every booking writes a confirmation to the message log, so the log is history a clinic keeps, not a reason to
        // refuse the deletion. The rows carry the patient's number and the appointment details: they are scrubbed and
        // handed to the clinic's alias, which keeps the kind, status, clinic and time of each message.
        // IgnoreQueryFilters matches the preflight check: the message log is clinic-scoped, and a row that the scope
        // hides from this request is still a row the deletion has to scrub.
        var messages = await db.OutboundMessages.IgnoreQueryFilters().Where(m => m.UserId == id || m.To == phone).ToListAsync(ct);
        var sends = await db.RecallSends.IgnoreQueryFilters().Where(r => r.PatientUserId == id).ToListAsync(ct);
        if (rows.Count == 0 && messages.Count == 0 && sends.Count == 0)
        {
            return;
        }

        var ids = rows.Select(a => a.Id).ToArray();
        // Free text can contain diagnoses, names and phone numbers. Do not destroy it or claim it is anonymized, with one
        // exception: the note on a booking this deletion cancels describes a visit that never happened, so it is cleared
        // with the cancellation and is not a reason to refuse. A note on a visit that did happen stays where it is, and
        // the account goes to support.
        // Family, payment, insurance and video rows may require someone with the right policy or provider access.
        if (rows.Any(a => a.PatientUserId != id || a.Slot is null || a.FamilyMemberId != null
                || a.Mode != AppointmentMode.InPerson || a.InsuranceProviderId != null || a.InsuranceMemberNumber != null
                || a.InsuranceNote != null || a.InsuranceStatus != null
                || (!string.IsNullOrWhiteSpace(a.PatientNote) && !CancelledByDeletion(a, now))
                || !string.IsNullOrWhiteSpace(a.CancelReason) || a.Status is AppointmentStatus.CheckedIn or AppointmentStatus.InProgress
                || (a.Slot.StartsAt <= now && a.Slot.EndsAt > now && a.Status is AppointmentStatus.Pending or AppointmentStatus.Confirmed))
            || await db.Payments.IgnoreQueryFilters().AnyAsync(p => p.AppointmentId != null && ids.Contains(p.AppointmentId.Value), ct)
            || await db.Reviews.IgnoreQueryFilters().AnyAsync(r => r.PatientUserId == id || ids.Contains(r.AppointmentId), ct))
        {
            throw new ApiException(ErrorCodes.AccountDeleteRequiresSupport);
        }

        var redemptions = await db.CouponRedemptions.IgnoreQueryFilters().Where(r => r.PatientUserId == id).ToListAsync(ct);
        if (redemptions.Any(r => !ids.Contains(r.AppointmentId)))
        {
            throw new ApiException(ErrorCodes.AccountDeleteRequiresSupport);
        }

        var campaignIds = sends.Select(s => s.CampaignId).Distinct().ToArray();
        var campaignClinics = new Dictionary<Guid, Guid>();
        if (campaignIds.Length > 0)
        {
            campaignClinics = await db.RecallCampaigns.Where(c => campaignIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, c => c.ClinicId, ct);
        }

        // One alias per clinic, made on first use so a message or a recall row with no appointment behind it still lands
        // somewhere that belongs to its clinic.
        var aliases = new Dictionary<Guid, User>();
        async Task<User> AliasForAsync(Guid clinicId)
        {
            if (aliases.TryGetValue(clinicId, out var existing))
            {
                return existing;
            }

            var created = new User
            {
                Phone = "~" + Guid.NewGuid().ToString("N")[..19],
                Role = UserRole.Patient,
                IsActive = false,
                WhatsAppOptIn = false,
                MarketingOptIn = false,
                CreatedAt = now,
            };
            db.Users.Add(created);
            // Save the principal before changing the creator's scalar FK (it has no navigation property).
            await db.SaveChangesAsync(ct);
            aliases[clinicId] = created;
            return created;
        }

        foreach (var clinic in rows.GroupBy(a => a.ClinicId))
        {
            var alias = await AliasForAsync(clinic.Key);
            foreach (var appointment in clinic)
            {
                appointment.PatientUserId = alias.Id;
                appointment.Patient = alias;
                if (appointment.CreatedByUserId == id)
                {
                    appointment.CreatedByUserId = alias.Id;
                }

                if (CancelledByDeletion(appointment, now))
                {
                    var oldStatus = appointment.Status;
                    appointment.Status = AppointmentStatus.Cancelled;
                    appointment.CancelledBy = CancelledBy.Patient;
                    // The note belongs to a visit that never happened, so it goes with the cancellation rather than
                    // leaving the patient's own words on a booking the clinic has no reason to keep reading.
                    var noteCleared = !string.IsNullOrWhiteSpace(appointment.PatientNote);
                    appointment.PatientNote = null;
                    appointment.UpdatedAt = now;
                    // CancelledByDeletion only says yes for a booking that has a slot, which is the slot being freed.
                    var freed = appointment.Slot!;
                    if (freed.Status == SlotStatus.Reserved)
                    {
                        freed.Status = SlotStatus.Open;
                    }

                    await coupons.ReleaseAsync(appointment.Id, ct);
                    // The audit row says the note went with the cancellation, so the clinic can tell a booking that had one
                    // from one that did not, without the text itself.
                    object after = noteCleared
                        ? new { Status = "Cancelled", PatientNoteCleared = true }
                        : new { Status = "Cancelled" };

                    db.ClinicAuditLog.Add(ClinicAudit.Record(clinic.Key, alias.Id, NoticeEntity, appointment.Id, NoticeAction, now,
                        before: new { Status = oldStatus.ToString() },
                        after: after));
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

        foreach (var message in messages)
        {
            message.UserId = message.ClinicId is { } clinicId ? (await AliasForAsync(clinicId)).Id : null;
            message.To = "";
            message.Body = "";
            // A provider failure is recorded with the address it was sent to, so the error text can hold the number too.
            message.Error = null;
        }

        foreach (var send in sends)
        {
            if (campaignClinics.TryGetValue(send.CampaignId, out var clinicId))
            {
                send.PatientUserId = (await AliasForAsync(clinicId)).Id;
            }
        }

        await db.SaveChangesAsync(ct);
    }
}
