using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Console.Features.Audit;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.DoctorVerification;
using Moonlight.Api.Infrastructure;
using Moonlight.Api.Infrastructure.Storage;

namespace Moonlight.Api.Console.Features.Verifications;

/// <summary>One submission as the console reviews it: who sent it, from which clinic, the papers, and what the decision stands for now.</summary>
public sealed record ConsoleDoctorVerificationDto(
    Guid Id,
    Guid DoctorId,
    Guid DoctorUserId,
    string DoctorNameAr,
    string DoctorNameEn,
    Guid ClinicId,
    string ClinicNameAr,
    string ClinicNameEn,
    string SyndicateNumber,
    string Status,
    string? RejectReason,
    Guid SubmittedByUserId,
    string? SubmittedByName,
    DateTime SubmittedAt,
    Guid? ReviewedByPlatformAdminId,
    string? ReviewedByName,
    DateTime? ReviewedAt,
    string CardFileName,
    long CardBytes,
    bool Verified,
    bool NeedsReview);

/// <summary>One page of submissions, with the count the console's badge shows: how many are waiting for a decision.</summary>
public sealed record ConsoleDoctorVerificationsDto(
    IReadOnlyList<ConsoleDoctorVerificationDto> Items,
    int Page,
    int PageSize,
    int TotalCount,
    int PendingCount);

/// <summary>The console's reason for refusing a submission. Mandatory, at most 500 characters.</summary>
public sealed record RejectDoctorVerificationDto(string? Reason);

/// <summary>
/// The console's review of a doctor's papers: every submission with its doctor and clinic, one submission in full, the
/// card photo, and the approve or refuse decision with its reason. Reading a card is audited like the decision is: the
/// console is the only place a person's syndicate card is opened, and the log says who opened it.
/// </summary>
public sealed class DoctorVerificationConsoleService(
    MoonlightDbContext db,
    AuditLog audit,
    CurrentUser current,
    TimeProvider clock,
    IRecordFileStorage storage)
{
    public const int MaxRejectReasonLength = 500;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<ConsoleDoctorVerificationsDto> ListAsync(
        string? status,
        Guid? clinicId,
        bool? needsReview,
        PageRequest page,
        CancellationToken ct)
    {
        var wanted = ParseStatus(status);
        var query = db.DoctorVerificationRequests.AsNoTracking().IgnoreQueryFilters();
        if (wanted is { } state)
        {
            query = query.Where(r => r.Status == state);
        }

        if (clinicId is { } clinic)
        {
            query = query.Where(r => r.ClinicId == clinic);
        }

        var pendingCount = await db.DoctorVerificationRequests.AsNoTracking().IgnoreQueryFilters()
            .CountAsync(r => r.Status == DoctorVerificationStatus.Pending, ct);

        // "Needs review" is a question about the doctor's data today, not a column: it is answered after the rows are
        // read, so the whole approved set is filtered in memory and paged from there. Approved rows are a handful per
        // doctor, so this stays small.
        if (needsReview == true)
        {
            var approvedRows = await query
                .Where(r => r.Status == DoctorVerificationStatus.Approved)
                .OrderByDescending(r => r.ReviewedAt).ThenByDescending(r => r.Id)
                .ToListAsync(ct);
            var mapped = await MapAsync(approvedRows, ct);
            var flagged = mapped.Where(r => r.NeedsReview).ToList();
            return new ConsoleDoctorVerificationsDto(
                flagged.Skip(page.Skip).Take(page.PageSize).ToList(),
                page.Page,
                page.PageSize,
                flagged.Count,
                pendingCount);
        }

        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderByDescending(r => r.SubmittedAt).ThenByDescending(r => r.Id)
            .Skip(page.Skip).Take(page.PageSize)
            .ToListAsync(ct);
        return new ConsoleDoctorVerificationsDto(await MapAsync(rows, ct), page.Page, page.PageSize, total, pendingCount);
    }

    public async Task<ConsoleDoctorVerificationDto> GetAsync(Guid id, CancellationToken ct)
    {
        var row = await db.DoctorVerificationRequests.AsNoTracking().IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.Id == id, ct)
            ?? throw ApiException.NotFound();
        var mapped = await MapAsync([row], ct);
        return mapped[0];
    }

    /// <summary>The card photo itself. Every read is written to the console audit log, with the submission and the doctor.</summary>
    public async Task<VerificationCardFile> OpenCardAsync(Guid id, CancellationToken ct)
    {
        var row = await db.DoctorVerificationRequests.AsNoTracking().IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.Id == id, ct)
            ?? throw ApiException.NotFound();
        var content = await storage.OpenAsync(row.CardFileKey, ct) ?? throw ApiException.NotFound();
        audit.Add(
            await ActorAsync(ct),
            "verification.card.viewed",
            row.ClinicId,
            new { verificationId = row.Id, doctorUserId = row.DoctorUserId, doctorId = row.DoctorId });
        await db.SaveChangesAsync(ct);
        return new VerificationCardFile(content, row.CardContentType, row.CardFileName);
    }

    /// <summary>
    /// Approve the papers. The fingerprint is taken now, from the doctor's current name and the submitted syndicate
    /// number and card: the badge is right from this moment only while those stay as they are.
    /// </summary>
    public async Task<ConsoleDoctorVerificationDto> ApproveAsync(Guid id, CancellationToken ct)
    {
        var row = await PendingAsync(id, ct);
        var doctor = await db.Doctors.AsNoTracking().FirstOrDefaultAsync(d => d.Id == row.DoctorId, ct)
            ?? throw ApiException.NotFound();
        var now = Now;
        row.Status = DoctorVerificationStatus.Approved;
        row.ReviewedByPlatformAdminId = current.Id;
        row.ReviewedAt = now;
        row.RejectReason = null;
        row.Fingerprint = DoctorVerificationBadges.Fingerprint(doctor.NameAr, doctor.NameEn, row.SyndicateNumber, row.CardFileKey);
        audit.Add(
            await ActorAsync(ct),
            "verification.approved",
            row.ClinicId,
            new { verificationId = row.Id, doctorUserId = row.DoctorUserId, doctorId = row.DoctorId, row.SyndicateNumber });
        await db.SaveChangesAsync(ct);
        return await GetAsync(id, ct);
    }

    /// <summary>Refuse the papers with a reason the doctor reads and acts on. The reason is required.</summary>
    public async Task<ConsoleDoctorVerificationDto> RejectAsync(Guid id, RejectDoctorVerificationDto request, CancellationToken ct)
    {
        var reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
        new ValidationErrors()
            .Require(reason is not null, "reason", "A reason is required: the doctor reads it and sends his papers again.")
            .Require(reason is null or { Length: <= MaxRejectReasonLength }, "reason", $"reason must be at most {MaxRejectReasonLength} characters.")
            .ThrowIfAny();

        var row = await PendingAsync(id, ct);
        row.Status = DoctorVerificationStatus.Rejected;
        row.ReviewedByPlatformAdminId = current.Id;
        row.ReviewedAt = Now;
        row.RejectReason = reason;
        audit.Add(
            await ActorAsync(ct),
            "verification.rejected",
            row.ClinicId,
            new { verificationId = row.Id, doctorUserId = row.DoctorUserId, doctorId = row.DoctorId, reason });
        await db.SaveChangesAsync(ct);
        return await GetAsync(id, ct);
    }

    private async Task<DoctorVerificationRequest> PendingAsync(Guid id, CancellationToken ct)
    {
        var row = await db.DoctorVerificationRequests.IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.Id == id, ct)
            ?? throw ApiException.NotFound();
        if (row.Status != DoctorVerificationStatus.Pending)
        {
            throw new ApiException(ErrorCodes.DoctorVerificationReviewed);
        }

        return row;
    }

    private async Task<List<ConsoleDoctorVerificationDto>> MapAsync(IReadOnlyList<DoctorVerificationRequest> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var doctorIds = rows.Select(r => r.DoctorId).Distinct().ToList();
        var clinicIds = rows.Select(r => r.ClinicId).Distinct().ToList();
        var userIds = rows.Select(r => r.SubmittedByUserId)
            .Concat(rows.Where(r => r.ReviewedByPlatformAdminId is not null).Select(r => r.ReviewedByPlatformAdminId!.Value))
            .Distinct()
            .ToList();
        var doctors = await db.Doctors.AsNoTracking()
            .Where(d => doctorIds.Contains(d.Id))
            .Select(d => new { d.Id, d.UserId, d.ClinicId, d.NameAr, d.NameEn })
            .ToDictionaryAsync(d => d.Id, ct);
        var clinics = await db.Clinics.AsNoTracking()
            .Where(c => clinicIds.Contains(c.Id))
            .Select(c => new { c.Id, c.NameAr, c.NameEn })
            .ToDictionaryAsync(c => c.Id, ct);
        var people = await db.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .Select(u => new { u.Id, u.FullName, u.Email })
            .ToDictionaryAsync(u => u.Id, ct);
        var approvals = await DoctorVerificationBadges.ApprovedByPersonAsync(db, rows.Select(r => r.DoctorUserId).Distinct().ToList(), ct);

        return rows.Select(row =>
        {
            doctors.TryGetValue(row.DoctorId, out var doctor);
            clinics.TryGetValue(row.ClinicId, out var clinic);
            var personApprovals = approvals.GetValueOrDefault(row.DoctorUserId);
            var verified = doctor is not null
                && DoctorVerificationBadges.IsVerified(doctor.NameAr, doctor.NameEn, personApprovals);
            return new ConsoleDoctorVerificationDto(
                row.Id,
                row.DoctorId,
                row.DoctorUserId,
                doctor?.NameAr ?? "",
                doctor?.NameEn ?? "",
                row.ClinicId,
                clinic?.NameAr ?? "",
                clinic?.NameEn ?? "",
                row.SyndicateNumber,
                DoctorVerificationStates.Of(row.Status),
                row.RejectReason,
                row.SubmittedByUserId,
                people.TryGetValue(row.SubmittedByUserId, out var submitter) ? submitter.FullName : null,
                row.SubmittedAt,
                row.ReviewedByPlatformAdminId,
                row.ReviewedByPlatformAdminId is { } reviewerId && people.TryGetValue(reviewerId, out var reviewer)
                    ? reviewer.Email ?? reviewer.FullName
                    : null,
                row.ReviewedAt,
                row.CardFileName,
                row.CardBytes,
                verified,
                DoctorVerificationBadges.NeedsReview(personApprovals, verified));
        }).ToList();
    }

    private async Task<string> ActorAsync(CancellationToken ct)
    {
        var admin = await db.Users.AsNoTracking().Where(u => u.Id == current.Id).Select(u => new { u.Email, u.FullName }).FirstOrDefaultAsync(ct);
        return admin?.Email ?? admin?.FullName ?? current.Id.ToString();
    }

    private static DoctorVerificationStatus? ParseStatus(string? status) => status?.Trim().ToLowerInvariant() switch
    {
        null or "" or "all" => null,
        DoctorVerificationStates.Pending => DoctorVerificationStatus.Pending,
        DoctorVerificationStates.Approved => DoctorVerificationStatus.Approved,
        DoctorVerificationStates.Rejected => DoctorVerificationStatus.Rejected,
        _ => throw ApiException.Validation("status", "status must be pending, approved, rejected or all."),
    };
}

public static class DoctorVerificationConsoleEndpoints
{
    public static void MapDoctorVerifications(this RouteGroupBuilder api)
    {
        var verifications = api.MapGroup("doctor-verifications").WithTags("Doctor verifications");

        verifications.MapGet("", (string? status, Guid? clinicId, bool? needsReview, int? page, int? pageSize, DoctorVerificationConsoleService service, CancellationToken ct) =>
            service.ListAsync(status, clinicId, needsReview, PageRequest.Create(page, pageSize), ct));

        verifications.MapGet("{id:guid}", (Guid id, DoctorVerificationConsoleService service, CancellationToken ct) =>
            service.GetAsync(id, ct));

        verifications.MapGet("{id:guid}/card", async (Guid id, DoctorVerificationConsoleService service, CancellationToken ct) =>
        {
            var card = await service.OpenCardAsync(id, ct);
            return Results.File(card.Content, card.ContentType);
        });

        verifications.MapPost("{id:guid}/approve", (Guid id, DoctorVerificationConsoleService service, CancellationToken ct) =>
            service.ApproveAsync(id, ct));

        verifications.MapPost("{id:guid}/reject", (Guid id, RejectDoctorVerificationDto request, DoctorVerificationConsoleService service, CancellationToken ct) =>
            service.RejectAsync(id, request, ct));
    }
}
