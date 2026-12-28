using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Console.Features.Audit;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Admin;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Console.Features.Signups;

/// <summary>
/// The console's review of the public "register your clinic" form. Nothing here creates anything until an admin approves,
/// and the approval is the only place a patient account becomes a doctor account (CS1, issue #290).
/// </summary>
/// <summary>
/// The approval: the clinic's own fields, the call confirmation when the number already books as a patient, and the
/// doctor's name as the admin corrected it in the dialog. A name that is not sent falls back to what the doctor typed.
/// </summary>
public sealed record ApproveClinicRequestDto(
    CreateClinicDto Clinic,
    bool? PatientAccountCallConfirmed = null,
    string? DoctorNameAr = null,
    string? DoctorNameEn = null);

public sealed record RejectClinicRequestDto(string? Reason);

public sealed record ClinicRequestDto(
    Guid Id,
    string DoctorNameAr,
    string DoctorNameEn,
    string Phone,
    Guid SpecialtyId,
    string? SpecialtyNameAr,
    string? SpecialtyNameEn,
    string ClinicNameAr,
    string ClinicNameEn,
    Guid GovernorateId,
    Guid CityId,
    string? GovernorateNameAr,
    string? GovernorateNameEn,
    string? CityNameAr,
    string? CityNameEn,
    string SyndicateNumber,
    string? Note,
    string Status,
    string? RejectReason,
    DateTime CreatedAt,
    DateTime? DecidedAt,
    Guid? DecidedByAdminId,
    Guid? CreatedClinicId,
    bool PhoneHasPatientAccount,
    string? AccountRole);

public sealed record ClinicRequestsPage(IReadOnlyList<ClinicRequestDto> Items, int Page, int PageSize, int TotalCount, int PendingCount);

public sealed record ClinicRequestApprovedDto(ClinicRequestDto Request, ClinicDto Clinic, AdminUserDto Owner, bool OwnerWasExistingPatient);

public sealed class ClinicRequestService(
    MoonlightDbContext db,
    AdminService admin,
    AuditLog audit,
    CurrentUser current,
    TimeProvider clock,
    ClinicFeatureOverrides overrides)
{
    public async Task<ClinicRequestsPage> ListAsync(string? status, PageRequest page, CancellationToken ct)
    {
        var wanted = ParseStatus(status);
        var query = db.ClinicSignupRequests.AsNoTracking();
        if (wanted is { } value)
        {
            query = query.Where(r => r.Status == value);
        }

        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderBy(r => r.Status == ClinicSignupStatus.Pending ? 0 : 1)
            .ThenByDescending(r => r.CreatedAt)
            .Skip((page.Page - 1) * page.PageSize).Take(page.PageSize)
            .ToListAsync(ct);
        var pending = await db.ClinicSignupRequests.CountAsync(r => r.Status == ClinicSignupStatus.Pending, ct);
        var items = new List<ClinicRequestDto>();
        foreach (var row in rows)
        {
            items.Add(await ToDtoAsync(row, ct));
        }

        return new ClinicRequestsPage(items, page.Page, page.PageSize, total, pending);
    }

    public async Task<ClinicRequestDto> GetAsync(Guid id, CancellationToken ct) =>
        await ToDtoAsync(await db.ClinicSignupRequests.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct) ?? throw ApiException.NotFound(), ct);

    public async Task<ClinicRequestDto> RejectAsync(Guid id, RejectClinicRequestDto request, CancellationToken ct)
    {
        var reason = request.Reason?.Trim();
        new ValidationErrors()
            .Require(reason is { Length: >= 3 and <= 500 }, "reason", "reason must be between 3 and 500 characters.")
            .ThrowIfAny();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var row = await LockAsync(id, ct);
        RequirePending(row);

        row.Status = ClinicSignupStatus.Rejected;
        row.RejectReason = reason;
        row.DecidedAt = clock.GetUtcNow().UtcDateTime;
        row.DecidedByAdminId = current.Id;
        audit.Add(await ActorAsync(ct), "clinic.request.rejected", null, new { requestId = row.Id, reason });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return await ToDtoAsync(row, ct);
    }

    /// <summary>
    /// One transaction: the clinic, the owner doctor and the request's own status, or none of them. A phone that already
    /// books as a patient becomes the doctor account only after the admin has confirmed the number by phone, because the
    /// form's number is not verified (owner decision, Dec 28, 2026).
    /// </summary>
    public async Task<ClinicRequestApprovedDto> ApproveAsync(Guid id, ApproveClinicRequestDto request, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var row = await LockAsync(id, ct);
        RequirePending(row);

        // The admin may correct the doctor's name in the approval dialog; what is approved is what the doctor row carries.
        new ValidationErrors()
            .Require(string.IsNullOrWhiteSpace(request.DoctorNameAr) || request.DoctorNameAr.Trim().Length <= 200, "doctorNameAr", "doctorNameAr must be at most 200 characters.")
            .Require(string.IsNullOrWhiteSpace(request.DoctorNameEn) || request.DoctorNameEn.Trim().Length <= 200, "doctorNameEn", "doctorNameEn must be at most 200 characters.")
            .ThrowIfAny();
        var doctorNameAr = string.IsNullOrWhiteSpace(request.DoctorNameAr) ? row.DoctorNameAr : request.DoctorNameAr.Trim();
        var doctorNameEn = string.IsNullOrWhiteSpace(request.DoctorNameEn) ? row.DoctorNameEn : request.DoctorNameEn.Trim();

        // Decided before anything is written: a number that is staff, a super admin or switched off cannot own a clinic,
        // and a patient's number needs the call first. Refusing here keeps the clinic out of the database entirely.
        var account = await db.Users.FirstOrDefaultAsync(u => u.Phone == row.Phone, ct);
        if (account is not null && (!account.IsActive || account.Role is UserRole.ClinicStaff or UserRole.PlatformAdmin))
        {
            throw new ApiException(ErrorCodes.PhoneInUse);
        }

        // Read before anything is written: the conversion below changes this very entity's role, so asking afterwards would
        // answer "not a patient" and lose the fact in the audit and in the response (CS1 review, Dec 28, 2026).
        var wasPatient = account is { Role: UserRole.Patient };
        if (wasPatient && request.PatientAccountCallConfirmed != true)
        {
            throw new ApiException(ErrorCodes.PatientAccountConfirmationRequired);
        }

        // The clinic and the owner, through the same rules the console's own create screens use.
        ClinicDto clinic;
        AdminUserDto created;
        try
        {
            clinic = await admin.CreateClinicAsync(request.Clinic, ct);
            var owner = new CreateUserDto(
                row.Phone,
                account?.FullName ?? doctorNameEn,
                UserRole.Doctor,
                doctorNameAr,
                doctorNameEn,
                row.SpecialtyId,
                IsAdmin: true);
            created = wasPatient
                ? await admin.ConvertPatientToDoctorAsync(account!, clinic.Id, owner, ct)
                : await admin.CreateUserAsync(clinic.Id, owner, ct);
        }
        catch
        {
            // Both create paths refresh the switches cache inside this transaction, so a failure that rolls the clinic back
            // would leave it in the running server's cache. Refresh it again before the refusal leaves the endpoint.
            await overrides.RefreshAsync(CancellationToken.None);
            throw;
        }

        row.Status = ClinicSignupStatus.Approved;
        row.DecidedAt = clock.GetUtcNow().UtcDateTime;
        row.DecidedByAdminId = current.Id;
        row.CreatedClinicId = clinic.Id;
        audit.Add(await ActorAsync(ct), "clinic.request.approved", clinic.Id, new
        {
            requestId = row.Id,
            clinicId = clinic.Id,
            ownerUserId = created.Id,
            ownerWasExistingPatient = wasPatient,
            patientAccountCallConfirmed = request.PatientAccountCallConfirmed == true,
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        // The switches cache is refreshed after the commit: a rolled-back approval must not leave a new clinic's switches
        // in the running server.
        await overrides.RefreshAsync(ct);

        return new ClinicRequestApprovedDto(
            await ToDtoAsync(row, ct),
            await admin.GetClinicAsync(clinic.Id, ct),
            created,
            wasPatient);
    }

    private static void RequirePending(ClinicSignupRequest row)
    {
        if (row.Status != ClinicSignupStatus.Pending)
        {
            throw new ApiException(ErrorCodes.ClinicRequestNotPending);
        }
    }

    private async Task<ClinicSignupRequest> LockAsync(Guid id, CancellationToken ct)
    {
        var rows = await db.ClinicSignupRequests
            .FromSql($"SELECT * FROM clinic_signup_requests WHERE id = {id} FOR UPDATE")
            .ToListAsync(ct);
        return rows.SingleOrDefault() ?? throw ApiException.NotFound();
    }

    private async Task<string> ActorAsync(CancellationToken ct) =>
        await db.Users.AsNoTracking().Where(u => u.Id == current.Id).Select(u => u.Email).FirstOrDefaultAsync(ct)
        ?? current.Id.ToString();

    private static ClinicSignupStatus? ParseStatus(string? status) => status?.Trim().ToLowerInvariant() switch
    {
        null or "" or "pending" => ClinicSignupStatus.Pending,
        "approved" => ClinicSignupStatus.Approved,
        "rejected" => ClinicSignupStatus.Rejected,
        "all" => null,
        _ => throw ApiException.Validation("status", "status must be pending, approved, rejected or all."),
    };

    private async Task<ClinicRequestDto> ToDtoAsync(ClinicSignupRequest row, CancellationToken ct)
    {
        var specialty = await db.Specialties.AsNoTracking().FirstOrDefaultAsync(s => s.Id == row.SpecialtyId, ct);
        var governorate = await db.Governorates.AsNoTracking().FirstOrDefaultAsync(g => g.Id == row.GovernorateId, ct);
        var city = await db.Cities.AsNoTracking().FirstOrDefaultAsync(c => c.Id == row.CityId, ct);
        var accountRole = await db.Users.AsNoTracking().Where(u => u.Phone == row.Phone).Select(u => (UserRole?)u.Role).FirstOrDefaultAsync(ct);
        return new ClinicRequestDto(
            row.Id,
            row.DoctorNameAr,
            row.DoctorNameEn,
            row.Phone,
            row.SpecialtyId,
            specialty?.NameAr,
            specialty?.NameEn,
            row.ClinicNameAr,
            row.ClinicNameEn,
            row.GovernorateId,
            row.CityId,
            governorate?.NameAr,
            governorate?.NameEn,
            city?.NameAr,
            city?.NameEn,
            row.SyndicateNumber,
            row.Note,
            row.Status.ToString().ToLowerInvariant(),
            row.RejectReason,
            row.CreatedAt,
            row.DecidedAt,
            row.DecidedByAdminId,
            row.CreatedClinicId,
            accountRole == UserRole.Patient,
            accountRole?.ToString());
    }
}

public static class ClinicRequestEndpoints
{
    public static void MapClinicRequests(this RouteGroupBuilder api)
    {
        var requests = api.MapGroup("clinic-requests").WithTags("Clinic requests");

        requests.MapGet("", (string? status, int? page, int? pageSize, ClinicRequestService service, CancellationToken ct) =>
            service.ListAsync(status, PageRequest.Create(page, pageSize), ct));

        requests.MapGet("{id:guid}", (Guid id, ClinicRequestService service, CancellationToken ct) =>
            service.GetAsync(id, ct));

        requests.MapPost("{id:guid}/approve", (Guid id, ApproveClinicRequestDto request, ClinicRequestService service, CancellationToken ct) =>
            service.ApproveAsync(id, request, ct));

        requests.MapPost("{id:guid}/reject", (Guid id, RejectClinicRequestDto request, ClinicRequestService service, CancellationToken ct) =>
            service.RejectAsync(id, request, ct));
    }
}
