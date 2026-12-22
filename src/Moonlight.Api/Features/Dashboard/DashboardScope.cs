using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Auth;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Dashboard;

// Resource scope for dashboard callers: a Doctor reaches only their own doctor row, ClinicStaff every doctor of their clinic.
// Anything outside the scope is reported as NOT_FOUND so existence is never leaked.
public sealed class DashboardScope(MoonlightDbContext db, CurrentUser current)
{
    public Guid ClinicId
    {
        get
        {
            EnsureMember();
            return current.ClinicId ?? throw new ApiException(ErrorCodes.Forbidden);
        }
    }

    public bool IsDoctor
    {
        get
        {
            EnsureMember();
            return current.Role == UserRole.Doctor;
        }
    }

    /// <summary>
    /// The doctor whose own rows a doctor-only caller may read, or null when the caller reads the whole clinic. Used by
    /// the reports so a doctor's own money and the plan money follow the same scoping the appointments already do.
    /// </summary>
    public Guid? OwnDoctorId => IsDoctor && !IsClinicAdmin ? current.DoctorId : null;

    /// <summary>
    /// The membership's admin flag, read from the database on every request so taking it away ends the admin access at
    /// once. An admin doctor's clinic-wide screens are the clinic's; his own screens (his slots, his appointments) stay his.
    /// </summary>
    public bool IsClinicAdmin
    {
        get
        {
            EnsureMember();
            if (current.ClinicId is not { } id)
            {
                return false;
            }

            _isAdmin ??= db.Memberships.Any(m => m.UserId == current.Id && m.ClinicId == id && m.IsClinicAdmin);
            return _isAdmin == true;
        }
    }

    private bool? _isAdmin;

    /// <summary>
    /// The clinic a session answers for is the membership behind it. Taking that membership away ends the session there
    /// and then: a token minted a minute ago answers 403 on the next call instead of working until it expires.
    /// </summary>
    private void EnsureMember()
    {
        var clinicId = current.ClinicId;
        if (clinicId is not { } id)
        {
            return;
        }

        _member ??= db.Memberships.Any(m => m.UserId == current.Id && m.ClinicId == id);
        if (_member != true)
        {
            throw new ApiException(ErrorCodes.Forbidden);
        }
    }

    private bool? _member;

    public IQueryable<Doctor> Doctors()
    {
        if (IsDoctor && !IsClinicAdmin)
        {
            var doctorId = current.DoctorId ?? throw new ApiException(ErrorCodes.Forbidden);
            return db.Doctors.Where(d => d.Id == doctorId);
        }

        var clinicId = ClinicId;
        return db.Doctors.Where(d => d.ClinicId == clinicId);
    }

    public IQueryable<Slot> Slots()
    {
        if (IsDoctor && !IsClinicAdmin)
        {
            var doctorId = current.DoctorId ?? throw new ApiException(ErrorCodes.Forbidden);
            return db.Slots.Where(s => s.DoctorId == doctorId);
        }

        var clinicId = ClinicId;
        return db.Slots.Where(s => s.ClinicId == clinicId);
    }

    public IQueryable<Appointment> Appointments()
    {
        if (IsDoctor && !IsClinicAdmin)
        {
            var doctorId = current.DoctorId ?? throw new ApiException(ErrorCodes.Forbidden);
            return db.Appointments.Where(a => a.Slot!.DoctorId == doctorId);
        }

        var clinicId = ClinicId;
        return db.Appointments.Where(a => a.Slot!.ClinicId == clinicId);
    }

    /// <summary>
    /// The clinic's money as this caller may see it. Every payment row carries the clinic it was taken in, so a
    /// clinic-wide caller sees all of them, including the ones taken against a patient account with no visit to find
    /// them through (a plan payment or credit): those used to drop out of the payments list and the balances screen
    /// while the revenue report counted them, which is where a 1,300 difference on one day came from
    /// (Ahmed, Dec 22, 2026). A doctor still sees only the money of his own visits and his own patients.
    /// </summary>
    public IQueryable<Payment> Payments()
    {
        if (IsDoctor && !IsClinicAdmin)
        {
            var appointments = Appointments();
            var appointmentIds = appointments.Select(a => a.Id);
            var patientIds = appointments.Select(a => a.PatientUserId);
            return db.Payments.Where(p => p.AppointmentId != null
                ? appointmentIds.Contains(p.AppointmentId.Value)
                : p.PatientUserId != null && patientIds.Contains(p.PatientUserId.Value));
        }

        var clinicId = ClinicId;
        return db.Payments.Where(p => p.ClinicId == clinicId);
    }

    public async Task<Doctor> RequireDoctorAsync(Guid doctorId, CancellationToken ct) =>
        await Doctors().Include(d => d.Clinic).FirstOrDefaultAsync(d => d.Id == doctorId, ct) ?? throw ApiException.NotFound();

    // What the clinic shows the public (its logo and cover) is an admin's call, not every staff member's.
    public async Task RequireClinicAdminAsync(CancellationToken ct)
    {
        var clinicId = ClinicId;
        if (!await db.IsClinicAdminAsync(current.Id, clinicId, ct))
        {
            throw new ApiException(ErrorCodes.Forbidden);
        }
    }

    public async Task<Clinic> RequireClinicAsync(CancellationToken ct)
    {
        var clinicId = ClinicId;
        return await db.Clinics.FirstOrDefaultAsync(c => c.Id == clinicId, ct) ?? throw ApiException.NotFound();
    }
}
