using System.Security.Cryptography;
using System.Text;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Team;
using Moonlight.Api.Infrastructure;
using Moonlight.Api.Infrastructure.Storage;

namespace Moonlight.Api.Features.DoctorVerification;

/// <summary>One doctor's verification as his clinic sees it: the last submission from this clinic, and whether the badge is right now.</summary>
public sealed record DoctorVerificationDto(
    Guid DoctorId,
    Guid DoctorUserId,
    string Status,
    string? SyndicateNumber,
    string? CardFileName,
    long? CardBytes,
    DateTime? SubmittedAt,
    DateTime? ReviewedAt,
    string? RejectReason,
    bool Verified,
    bool NeedsReview);

/// <summary>What a card download hands back: the file and what to serve it as.</summary>
public sealed record VerificationCardFile(Stream Content, string ContentType, string FileName);

/// <summary>The names a submission's status is reported under. <c>none</c> is a doctor who never submitted here.</summary>
public static class DoctorVerificationStates
{
    public const string None = "none";
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Rejected = "rejected";

    public static string Of(DoctorVerificationStatus? status) => status switch
    {
        DoctorVerificationStatus.Pending => Pending,
        DoctorVerificationStatus.Approved => Approved,
        DoctorVerificationStatus.Rejected => Rejected,
        _ => None,
    };
}

/// <summary>
/// The badge question, asked by the public catalogue and by the clinic's own screen: is this doctor row verified right
/// now? The answer is never stored on the doctor: an approval is right only while the doctor's current name, syndicate
/// number and card file still hash to the fingerprint taken when the console approved it, so changing the name, the
/// number or the card takes the badge away by itself. A submission waiting for the console, or one the console refused,
/// is not a change to the doctor and never takes the badge away on its own (Ahmed, Dec 21, 2026).
/// </summary>
public static class DoctorVerificationBadges
{
    /// <summary>SHA-256 over the doctor's two names, the syndicate number and the card file key, lower-case hex.</summary>
    public static string Fingerprint(string nameAr, string nameEn, string syndicateNumber, string cardFileKey)
    {
        var material = string.Join('\n', nameAr.Trim(), nameEn.Trim(), syndicateNumber.Trim(), cardFileKey.Trim());
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }

    /// <summary>The fingerprint this doctor row would have if its current data were approved with this submission's papers.</summary>
    public static string FingerprintOf(Doctor doctor, DoctorVerificationRequest approved) =>
        Fingerprint(doctor.NameAr, doctor.NameEn, approved.SyndicateNumber, approved.CardFileKey);

    /// <summary>
    /// Whether this doctor row shows the badge right now: the person was approved once and that approval still matches
    /// him. A pending or refused submission is not consulted at all.
    /// </summary>
    public static bool IsVerified(Doctor doctor, IReadOnlyList<DoctorVerificationRequest>? approvals) =>
        IsVerified(doctor.NameAr, doctor.NameEn, approvals);

    /// <summary>The same question for a caller that holds the doctor's two names rather than the row.</summary>
    public static bool IsVerified(string nameAr, string nameEn, IReadOnlyList<DoctorVerificationRequest>? approvals) =>
        approvals is not null
        && approvals.Any(a => a.Fingerprint == Fingerprint(nameAr, nameEn, a.SyndicateNumber, a.CardFileKey));

    /// <summary>
    /// The console's "needs review": the person was approved once, and no approval of his covers him any more. A person
    /// never approved, or one whose only submission is still waiting, is not under review.
    /// </summary>
    public static bool NeedsReview(IReadOnlyList<DoctorVerificationRequest>? approvals, bool verified) =>
        !verified && approvals is { Count: > 0 };

    /// <summary>
    /// The ids of the doctor rows that show the badge right now. Verification belongs to the person, so one approval
    /// covers every clinic he works in, but each row still has to match the fingerprint with its own name: a doctor
    /// renamed at one clinic loses the badge there and keeps it where his name did not change. A clinic with the switch
    /// off never shows it, whatever the console approved.
    /// </summary>
    public static async Task<HashSet<Guid>> VerifiedDoctorIdsAsync(
        MoonlightDbContext db,
        FeatureService features,
        IReadOnlyList<Doctor> doctors,
        CancellationToken ct)
    {
        var candidates = doctors.Where(d => features.IsEnabled(FeatureKeys.DoctorVerification, d.ClinicId)).ToList();
        if (candidates.Count == 0)
        {
            return new HashSet<Guid>();
        }

        var approvals = await ApprovedByPersonAsync(db, candidates.Select(d => d.UserId).Distinct().ToList(), ct);
        return candidates.Where(d => IsVerified(d, approvals.GetValueOrDefault(d.UserId))).Select(d => d.Id).ToHashSet();
    }

    /// <summary>
    /// Each person's approvals, newest first. Read across every clinic on purpose: the papers are the person's, and the
    /// clinic's own query filter would hide the approval another clinic of his sent.
    /// </summary>
    public static async Task<Dictionary<Guid, List<DoctorVerificationRequest>>> ApprovedByPersonAsync(
        MoonlightDbContext db,
        IReadOnlyList<Guid> doctorUserIds,
        CancellationToken ct)
    {
        var approvals = new Dictionary<Guid, List<DoctorVerificationRequest>>();
        if (doctorUserIds.Count == 0)
        {
            return approvals;
        }

        var rows = await db.DoctorVerificationRequests.AsNoTracking()
            .IgnoreQueryFilters()
            .Where(r => doctorUserIds.Contains(r.DoctorUserId) && r.Status == DoctorVerificationStatus.Approved)
            .OrderByDescending(r => r.ReviewedAt)
            .ThenByDescending(r => r.SubmittedAt)
            .ThenByDescending(r => r.Id)
            .ToListAsync(ct);

        foreach (var row in rows)
        {
            if (!approvals.TryGetValue(row.DoctorUserId, out var list))
            {
                approvals[row.DoctorUserId] = list = [];
            }

            list.Add(row);
        }

        return approvals;
    }
}

/// <summary>
/// A doctor's papers: the doctor himself or the clinic admin submits his syndicate number and card photo, the console
/// approves or refuses them, and the badge follows the person. Reception, which works the diary, is refused by role
/// before it learns whether the doctor exists (Ahmed, Dec 21, 2026).
/// </summary>
public sealed class DoctorVerificationService(
    MoonlightDbContext db,
    DashboardScope scope,
    CurrentUser current,
    TimeProvider clock,
    IVerificationCardStorage storage)
{
    /// <summary>The card photo is a picture of a paper card taken by a phone, so it is allowed more room than a profile photo.</summary>
    public const int MaxCardBytes = 5 * 1024 * 1024;

    public const int MaxSyndicateNumberLength = 30;

    /// <summary>One pending submission per person, whichever clinic sends it: the index that decides the race.</summary>
    public const string PendingIndex = "ux_doctor_verification_requests_pending";

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<DoctorVerificationDto> StateAsync(Guid doctorId, CancellationToken ct)
    {
        var doctor = await RequireVerifiableDoctorAsync(doctorId, ct);
        var latest = await LatestForClinicAsync(scope.ClinicId, doctor.UserId, ct);
        var approvals = (await DoctorVerificationBadges.ApprovedByPersonAsync(db, [doctor.UserId], ct))
            .GetValueOrDefault(doctor.UserId);
        var verified = DoctorVerificationBadges.IsVerified(doctor, approvals);
        return new DoctorVerificationDto(
            doctor.Id,
            doctor.UserId,
            DoctorVerificationStates.Of(latest?.Status),
            latest?.SyndicateNumber,
            latest?.CardFileName,
            latest?.CardBytes,
            latest?.SubmittedAt,
            latest?.ReviewedAt,
            // The reason is the doctor's to read: he is the one who has to send the papers again.
            latest?.RejectReason,
            verified,
            // An approval that no longer matches: the console lists him under "needs review", and the doctor is asked to
            // submit again. A person never approved, or one whose only submission is still waiting, is not "under review".
            DoctorVerificationBadges.NeedsReview(approvals, verified));
    }

    public async Task<DoctorVerificationDto> SubmitAsync(
        Guid doctorId,
        string? syndicateNumber,
        IFormFile? file,
        CancellationToken ct)
    {
        var doctor = await RequireVerifiableDoctorAsync(doctorId, ct);
        var number = string.IsNullOrWhiteSpace(syndicateNumber) ? null : syndicateNumber.Trim();
        new ValidationErrors()
            .Require(number is not null, "syndicateNumber", "The syndicate number is required.")
            .Require(number is null or { Length: <= MaxSyndicateNumberLength }, "syndicateNumber", $"The syndicate number must be at most {MaxSyndicateNumberLength} characters.")
            .ThrowIfAny();

        if (file is null || file.Length == 0)
        {
            throw ApiException.Validation("file", "A photo of the syndicate card is required.");
        }

        if (file.Length > MaxCardBytes)
        {
            throw ApiException.Validation("file", "The card photo must be 5 MB or smaller.");
        }

        await using var stream = file.OpenReadStream();
        var header = new byte[12];
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
        var extension = ImageSignature.Detect(header.AsSpan(0, read))
            ?? throw ApiException.Validation("file", "Only jpeg, png and webp images are accepted.");
        stream.Position = 0;

        // One pending submission per person, whichever clinic sends it: a second one while the console has not decided
        // yet would be two answers to one question.
        var pending = await db.DoctorVerificationRequests.AsNoTracking()
            .IgnoreQueryFilters()
            .AnyAsync(r => r.DoctorUserId == doctor.UserId && r.Status == DoctorVerificationStatus.Pending, ct);
        if (pending)
        {
            throw new ApiException(ErrorCodes.DoctorVerificationPending);
        }

        var now = Now;
        var fileName = SanitizeFileName(file.FileName);
        var key = await storage.SaveAsync($"{doctor.UserId:N}-{Guid.NewGuid():N}.{extension}", stream, ct);
        var request = new DoctorVerificationRequest
        {
            ClinicId = scope.ClinicId,
            DoctorUserId = doctor.UserId,
            DoctorId = doctor.Id,
            SyndicateNumber = number!,
            CardFileKey = key,
            CardContentType = ContentTypeOf(extension),
            CardFileName = fileName,
            CardBytes = file.Length,
            Status = DoctorVerificationStatus.Pending,
            SubmittedByUserId = current.Id,
            SubmittedAt = now,
            // Filled in by the console when it decides; a pending row carries the fingerprint of what was submitted so
            // the console's own list can show what the decision will cover.
            Fingerprint = DoctorVerificationBadges.Fingerprint(doctor.NameAr, doctor.NameEn, number!, key),
        };
        db.DoctorVerificationRequests.Add(request);
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            scope.ClinicId,
            current.Id,
            ClinicAudit.DoctorVerificationEntity,
            doctor.Id,
            ClinicAudit.DoctorVerificationSubmittedAction,
            now,
            after: new { syndicateNumber = number, cardFileName = fileName, cardBytes = file.Length }));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation(PendingIndex))
        {
            // Two uploads for the same doctor at the same moment: both passed the check above, and the database kept one
            // of them. The caller that lost the race gets the same answer as one that found the pending row first, not a
            // 500 (Ahmed, Dec 21, 2026).
            await TryDeleteAsync(key, ct);
            throw new ApiException(ErrorCodes.DoctorVerificationPending);
        }
        catch
        {
            // The row never landed, so the file it would have pointed at is deleted rather than left in the bucket.
            await TryDeleteAsync(key, ct);
            throw;
        }

        return await StateAsync(doctorId, ct);
    }

    /// <summary>
    /// The card photo itself, streamed from the private bucket through this endpoint: it is never handed out as a link.
    /// Every read is written to the clinic's audit log, whoever on the team opened it.
    /// </summary>
    public async Task<VerificationCardFile> OpenCardAsync(Guid doctorId, CancellationToken ct)
    {
        var doctor = await RequireVerifiableDoctorAsync(doctorId, ct);
        var latest = await LatestForClinicAsync(scope.ClinicId, doctor.UserId, ct)
            ?? throw ApiException.NotFound();
        var content = await storage.OpenAsync(latest.CardFileKey, ct) ?? throw ApiException.NotFound();
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            scope.ClinicId,
            current.Id,
            ClinicAudit.DoctorVerificationEntity,
            doctor.Id,
            ClinicAudit.DoctorVerificationCardViewedAction,
            Now,
            after: new { verificationId = latest.Id, doctorUserId = doctor.UserId }));
        await db.SaveChangesAsync(ct);
        return new VerificationCardFile(content, latest.CardContentType, latest.CardFileName);
    }

    /// <summary>
    /// Who may read or send one doctor's papers: the clinic admin for any doctor on his team, and a doctor for his own
    /// row only. Reception is refused by role, and a doctor reaching for a row that is not his is a 404 like any other
    /// doctor id that is not on his team.
    /// </summary>
    private async Task<Doctor> RequireVerifiableDoctorAsync(Guid doctorId, CancellationToken ct)
    {
        var actsAsDoctor = scope.IsDoctor && !scope.IsClinicAdmin;
        if (!actsAsDoctor)
        {
            await scope.RequireClinicAdminAsync(ct);
        }

        var doctor = await scope.RequireDoctorAsync(doctorId, ct);
        if (actsAsDoctor && doctor.UserId != current.Id)
        {
            throw ApiException.NotFound();
        }

        return doctor;
    }

    private Task<DoctorVerificationRequest?> LatestForClinicAsync(Guid clinicId, Guid doctorUserId, CancellationToken ct) =>
        db.DoctorVerificationRequests.AsNoTracking()
            .Where(r => r.ClinicId == clinicId && r.DoctorUserId == doctorUserId)
            .OrderByDescending(r => r.SubmittedAt)
            .ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync(ct);

    private async Task TryDeleteAsync(string key, CancellationToken ct)
    {
        try
        {
            await storage.DeleteAsync(key, ct);
        }
        catch
        {
            // Nothing to do about a file left behind: the request itself failed, and that is what the caller hears.
        }
    }

    // The client's own file name is shown back to a person reading the console, so it is kept, minus anything that could
    // read as a path or break the header.
    private static string SanitizeFileName(string? fileName)
    {
        var name = Path.GetFileName(fileName ?? "");
        if (string.IsNullOrWhiteSpace(name))
        {
            return "syndicate-card";
        }

        name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return name.Length > 200 ? name[^200..] : name;
    }

    private static string ContentTypeOf(string extension) => extension switch
    {
        "png" => "image/png",
        "webp" => "image/webp",
        _ => "image/jpeg",
    };
}
