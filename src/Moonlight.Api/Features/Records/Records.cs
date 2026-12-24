using System.Net.Mime;
using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Appointments;
using Moonlight.Api.Features.Auth;
using Moonlight.Api.Features.ClinicSettings;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Family;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;
using Moonlight.Api.Infrastructure;
using Moonlight.Api.Infrastructure.Storage;

namespace Moonlight.Api.Features.Records;

/// <summary>
/// One patient on the desk's list. <c>NoShowCount</c> is every no-show of the account at this clinic, all time; the two
/// fields after it are the clinic's no-show rule and are sent only while its switch is on: the count inside the window,
/// and whether it reaches the clinic's limit (the red badge).
/// </summary>
public sealed record PatientListItemDto(
    Guid Id,
    string? FullName,
    string Phone,
    DateTime? LastVisitAt,
    int AppointmentsCount,
    int NoShowCount,
    int? NoShowInWindow = null,
    bool? NoShowAlert = null,
    // Whether the clinic has this patient blocked right now, sent only while its block switch is on. The reason stays
    // with the admin: the list only marks the row (Ahmed, Dec 21, 2026).
    bool? Blocked = null,
    // True for a person the clinic wrote down who has no visit here yet: the id is the roster row's, not an account's, and
    // the file behind it does not open. Sent only while the clinic's patient-list switch is on.
    bool? RosterOnly = null);

/// <summary>One no-show the clinic's count is made of: the day of the visit, the doctor, and the desk's reason.</summary>
public sealed record PatientNoShowDto(Guid AppointmentId, DateOnly Date, string DoctorName, string? Reason, string? Note);

public sealed record MedicalInfoDto(Guid? FamilyMemberId, string? BloodType, string? Allergies, string? ChronicConditions, string? Medications, DateTime UpdatedAt);

/// <summary>
/// The medical info to save. Each medical field is optional on its own: a field the body leaves out keeps its stored
/// value, and one the body sends as <c>null</c> clears it (the dashboard empties a box that way). A body that carries
/// no field at all is refused, so an empty request can never wipe a file.
/// </summary>
/// <param name="FamilyMemberId">The family member whose info this is; null for the patient themself.</param>
/// <param name="BloodType">Undefined when the body left the field out, Null when it cleared it.</param>
/// <param name="Allergies">Undefined when the body left the field out, Null when it cleared it.</param>
/// <param name="ChronicConditions">Undefined when the body left the field out, Null when it cleared it.</param>
/// <param name="Medications">Undefined when the body left the field out, Null when it cleared it.</param>
public sealed record MedicalInfoInputDto(Guid? FamilyMemberId, JsonElement BloodType, JsonElement Allergies, JsonElement ChronicConditions, JsonElement Medications);

public sealed record RecordDto(
    Guid Id,
    Guid PatientUserId,
    Guid? FamilyMemberId,
    Guid? AppointmentId,
    Guid? DoctorId,
    Guid AuthorUserId,
    string? AuthorName,
    RecordKind Kind,
    string Title,
    string? Body,
    string? AttachmentUrl,
    bool VisibleToPatient,
    bool SignedByGuardian,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed record RecordInputDto(
    Guid? FamilyMemberId,
    Guid? AppointmentId,
    RecordKind? Kind,
    string? Title,
    string? Body,
    bool? VisibleToPatient);

public sealed record PatientDetailDto(
    PatientRefDto Patient,
    int NoShowCount,
    IReadOnlyList<FamilyMemberDto> FamilyMembers,
    MedicalInfoDto? MedicalInfo,
    IReadOnlyList<DashboardAppointmentDto> Appointments,
    IReadOnlyList<RecordDto> Records,
    // The clinic's no-show rule, sent only while its switch is on: the count inside the window, the red alert, and the
    // no-shows the count is made of, so the desk sees what the alert is about.
    int? NoShowInWindow = null,
    bool? NoShowAlert = null,
    IReadOnlyList<PatientNoShowDto>? NoShowsInWindow = null);

public sealed record PatientRecordDto(Guid Id, Guid? FamilyMemberId, RecordKind Kind, string Title, string? Body, string? AttachmentUrl, string? DoctorName, DateTime CreatedAt);

public sealed record MyRecordsDto(IReadOnlyList<PatientRecordDto> Entries, MedicalInfoDto? MedicalInfo);

public sealed record AttachmentUrlDto(string AttachmentUrl);

public sealed record AttachmentFileResult(Stream Content, string ContentType, string FileName);

public sealed record MedicalRecordAccessDto(Guid Id, MedicalRecordResource Resource, Guid ResourceId, Guid ActorUserId, string? ActorName, MedicalRecordAction Action, DateTime CreatedAt);

public sealed partial class RecordsService(
    MoonlightDbContext db,
    CurrentUser current,
    DashboardScope scope,
    AppointmentMapper mapper,
    Language lang,
    FeatureService features,
    PermissionService permissions,
    IRecordFileStorage storage,
    IOptions<StorageOptions> storageOptions,
    ILogger<RecordsService> log,
    TimeProvider clock)
{
    public const int MaxAttachmentBytes = 10 * 1024 * 1024;

    [GeneratedRegex("^(A|B|AB|O)[+-]$")]
    private static partial Regex BloodTypePattern();

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    // ---- Dashboard: patients -------------------------------------------------------------------------------------

    public async Task<(List<PatientListItemDto> Items, int Total)> ListPatientsAsync(string? search, Guid? doctorId, PageRequest page, CancellationToken ct)
    {
        var appointments = scope.Appointments().AsNoTracking();
        // The doctor filter answers "who did this doctor see or was booked with": every visit of his that was not
        // cancelled, so a patient who booked and never came still shows under him.
        if (doctorId is { } filterDoctor)
        {
            appointments = appointments.Where(a => a.Slot!.DoctorId == filterDoctor && a.Status != AppointmentStatus.Cancelled);
        }

        // F1: a caller who may not read a patient's number may not spell it out through the search either. With the key
        // the search works as it always did; without it a complete normalised number still finds the patient, and a
        // fragment matches names only (Claude's review, Dec 23, 2026).
        var phoneVisible = await permissions.HasAsync(PermissionKeys.PatientsPhone, ct);
        var users = db.Users.AsNoTracking().Where(u => appointments.Any(a => a.PatientUserId == u.Id));
        string? pattern = null;
        string? wholePhone = null;
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            pattern = "%" + term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            if (phoneVisible)
            {
                users = users.Where(u => EF.Functions.ILike(u.Phone, pattern) || (u.FullName != null && EF.Functions.ILike(u.FullName, pattern)));
            }
            else if (PhoneNumber.TryNormalize(term, out var whole))
            {
                wholePhone = whole;
                users = users.Where(u => u.Phone == whole || (u.FullName != null && EF.Functions.ILike(u.FullName, pattern)));
            }
            else
            {
                users = users.Where(u => u.FullName != null && EF.Functions.ILike(u.FullName, pattern));
            }
        }

        var visitRows = users.Select(u => new
        {
            u.Id,
            FullName = u.FullName,
            u.Phone,
            u.IsActive,
            LastVisitAt = appointments.Where(a => a.PatientUserId == u.Id && a.Status == AppointmentStatus.Completed).Max(a => (DateTime?)a.Slot!.StartsAt),
            Count = appointments.Count(a => a.PatientUserId == u.Id && a.Status != AppointmentStatus.Cancelled),
            NoShows = appointments.Count(a => a.PatientUserId == u.Id && a.Status == AppointmentStatus.NoShow),
            Roster = false,
        });

        // The clinic's own list sits next to the visits. A phone that belongs to an account with a visit here is that
        // account's row, shown once; the roster row only appears while nobody with that phone has been seen here. A doctor
        // filter asks about visits, which a roster row has none of. The roster is the clinic's own list, not a doctor's:
        // a doctor who is not the clinic's admin sees the patients of his own visits only, as he always has.
        var rosterOn = features.IsEnabled(FeatureKeys.PatientImport);
        var combined = visitRows;
        if (rosterOn && doctorId is null && scope.OwnDoctorId is null)
        {
            var clinicId = scope.ClinicId;
            var seen = scope.Appointments().AsNoTracking();
            var roster = db.ClinicPatients.AsNoTracking()
                .Where(r => r.ClinicId == clinicId)
                .Where(r => !db.Users.Any(u => u.Phone == r.Phone && seen.Any(a => a.PatientUserId == u.Id)));
            if (pattern is not null)
            {
                // The same rule as the visits above: without the phone key a fragment of a number matches names only,
                // and only a complete normalised number finds a person by phone.
                var like = pattern;
                var whole = wholePhone;
                roster = phoneVisible
                    ? roster.Where(r => EF.Functions.ILike(r.Phone, like) || EF.Functions.ILike(r.DisplayName, like))
                    : roster.Where(r => (whole != null && r.Phone == whole) || EF.Functions.ILike(r.DisplayName, like));
            }

            combined = visitRows.Concat(roster.Select(r => new
            {
                r.Id,
                FullName = (string?)r.DisplayName,
                r.Phone,
                IsActive = true,
                LastVisitAt = (DateTime?)null,
                Count = 0,
                NoShows = 0,
                Roster = true,
            }));
        }

        var total = await combined.CountAsync(ct);
        var rows = await combined
            .OrderByDescending(x => x.LastVisitAt).ThenBy(x => x.FullName).ThenBy(x => x.Id)
            .Skip(page.Skip).Take(page.PageSize)
            .ToListAsync(ct);
        // The clinic's no-show rule, when the switch is on: the count inside the window and the red badge that follows it.
        var visitIds = rows.Where(x => !x.Roster).Select(x => x.Id).ToList();
        var badges = await NoShowBadgesAsync(visitIds, ct);
        var blocked = await BlockedAsync(visitIds, ct);
        return (rows.Select(x => new PatientListItemDto(
            x.Id,
            x.FullName,
            PatientPhoneField.For(x.Phone, x.IsActive, phoneVisible),
            x.LastVisitAt,
            x.Count,
            x.NoShows,
            badges is null ? null : badges.Counts.GetValueOrDefault(x.Id),
            badges is null ? null : badges.Counts.GetValueOrDefault(x.Id) >= badges.Clinic.NoShowLimit,
            blocked is null ? null : blocked.Contains(x.Id),
            rosterOn ? x.Roster : null)).ToList(), total);
    }

    public async Task<PatientDetailDto> GetPatientAsync(Guid userId, Guid? familyMemberId, CancellationToken ct)
    {
        var patient = await RequirePatientAsync(userId, ct);
        if (familyMemberId is { } member)
        {
            await RequireMemberAsync(userId, member, ct);
        }

        // Opening the file is one row per open, not one per entry in it.
        LogAccess(MedicalRecordResource.PatientRecord, userId, MedicalRecordAction.Viewed, familyMemberId: familyMemberId, patientUserId: userId);
        await db.SaveChangesAsync(ct);

        // Only the family members this clinic has actually seen: a member who never booked here is not its business.
        var seenMembers = scope.Appointments().Where(a => a.PatientUserId == userId && a.FamilyMemberId != null)
            .Select(a => a.FamilyMemberId!.Value).Distinct();
        var members = await db.FamilyMembers.AsNoTracking()
            .Where(f => f.OwnerUserId == userId && seenMembers.Contains(f.Id))
            .OrderBy(f => f.CreatedAt).ToListAsync(ct);
        var info = await db.PatientMedicalInfos.AsNoTracking().FirstOrDefaultAsync(m => m.PatientUserId == userId && m.FamilyMemberId == familyMemberId, ct);

        var appointmentQuery = AppointmentMapper.WithDetails(scope.Appointments().AsNoTracking()).Where(a => a.PatientUserId == userId);
        if (familyMemberId is not null)
        {
            appointmentQuery = appointmentQuery.Where(a => a.FamilyMemberId == familyMemberId);
        }

        var appointments = await appointmentQuery.OrderByDescending(a => a.Slot!.StartsAt).Take(200).ToListAsync(ct);
        var records = await RecordQuery().Where(r => r.PatientUserId == userId && (familyMemberId == null || r.FamilyMemberId == familyMemberId))
            .OrderByDescending(r => r.CreatedAt).ThenBy(r => r.Id).ToListAsync(ct);

        var noShows = await scope.Appointments().AsNoTracking().CountAsync(a => a.PatientUserId == userId && a.Status == AppointmentStatus.NoShow, ct);

        // The clinic's no-show rule, when the switch is on: the count inside the window, the alert, and the visits behind it.
        var badges = await NoShowBadgesAsync([userId], ct);
        IReadOnlyList<PatientNoShowDto>? noShowsInWindow = null;
        if (badges is not null)
        {
            var zone = ClinicTime.FindZone(badges.Clinic.Timezone);
            noShowsInWindow = (await NoShowRule.InWindowAsync(db, badges.Clinic, userId, Now, ct))
                .Select(a => new PatientNoShowDto(
                    a.Id,
                    ClinicTime.LocalDate(a.Slot!.StartsAt, zone),
                    lang.Pick(a.Slot.Doctor!.NameAr, a.Slot.Doctor.NameEn),
                    a.NoShowReason?.ToString(),
                    a.NoShowNote))
                .ToList();
        }

        var phoneVisible = await permissions.HasAsync(PermissionKeys.PatientsPhone, ct);
        return new PatientDetailDto(
            mapper.ToPatientRef(patient, phoneVisible),
            noShows,
            members.Select(m => new FamilyMemberDto(m.Id, m.FullName, m.Relation, m.DateOfBirth, m.Gender, m.CreatedAt)).ToList(),
            info is null ? null : ToDto(info),
            appointments.Select(a => mapper.ToDashboardDto(a, phoneVisible)).ToList(),
            await ToRecordDtosAsync(records, ct),
            badges is null ? null : badges.Counts.GetValueOrDefault(userId),
            badges is null ? null : badges.Counts.GetValueOrDefault(userId) >= badges.Clinic.NoShowLimit,
            noShowsInWindow);
    }

    // The clinic's limit and the per-patient counts inside the window, read once per page. Null while the switch is off,
    // so nothing about the rule is sent to a client that never turned it on.
    private async Task<NoShowBadges?> NoShowBadgesAsync(IReadOnlyCollection<Guid> patientIds, CancellationToken ct)
    {
        if (!features.IsEnabled(FeatureKeys.NoShowRule))
        {
            return null;
        }

        var clinic = await scope.RequireClinicAsync(ct);
        return new NoShowBadges(clinic, await NoShowRule.CountsAsync(db, clinic, patientIds, Now, ct));
    }

    private sealed record NoShowBadges(Clinic Clinic, Dictionary<Guid, int> Counts);

    // The patients on this page the clinic has blocked, read once. Null while the block switch is off, so a client that
    // never turned it on is told nothing about blocking.
    private async Task<HashSet<Guid>?> BlockedAsync(IReadOnlyCollection<Guid> patientIds, CancellationToken ct)
    {
        if (!features.IsEnabled(FeatureKeys.PatientBlock))
        {
            return null;
        }

        return (await db.PatientClinicBlocks.AsNoTracking()
            .Where(b => b.ClinicId == scope.ClinicId && b.IsActive && patientIds.Contains(b.PatientUserId))
            .Select(b => b.PatientUserId)
            .ToListAsync(ct)).ToHashSet();
    }

    public async Task<MedicalInfoDto> SaveMedicalInfoAsync(Guid userId, MedicalInfoInputDto request, CancellationToken ct)
    {
        // Only the fields the body carries are written: a field it leaves out keeps its stored value, and a field it
        // sends as null is cleared, because a doctor emptying every box and pressing save means it. A body that carries
        // no field at all (an empty one) is refused, because it used to answer 200 and store a row of nulls, which reads
        // as "this patient has no medical history" to every clinician who opens the file after.
        var errors = new ValidationErrors();
        var bloodType = MedicalInfoField.Read(request.BloodType, "bloodType", errors);
        var allergies = MedicalInfoField.Read(request.Allergies, "allergies", errors);
        var chronicConditions = MedicalInfoField.Read(request.ChronicConditions, "chronicConditions", errors);
        var medications = MedicalInfoField.Read(request.Medications, "medications", errors);
        if (!bloodType.IsSet && !allergies.IsSet && !chronicConditions.IsSet && !medications.IsSet)
        {
            throw ApiException.Validation("medicalInfo", "Send at least one of bloodType, allergies, chronicConditions, medications.");
        }

        errors
            .RequireText(allergies.Value, "allergies", 2000, required: false)
            .RequireText(chronicConditions.Value, "chronicConditions", 2000, required: false)
            .RequireText(medications.Value, "medications", 2000, required: false)
            .Require(string.IsNullOrWhiteSpace(bloodType.Value) || BloodTypePattern().IsMatch(bloodType.Value.Trim().ToUpperInvariant()), "bloodType", "bloodType must be one of A+, A-, B+, B-, AB+, AB-, O+, O-.");
        errors.ThrowIfAny();
        await RequirePatientAsync(userId, ct);
        if (request.FamilyMemberId is { } member)
        {
            await RequireMemberAsync(userId, member, ct);
        }

        var info = await db.PatientMedicalInfos.FirstOrDefaultAsync(m => m.PatientUserId == userId && m.FamilyMemberId == request.FamilyMemberId, ct);
        if (info is null)
        {
            info = new PatientMedicalInfo { PatientUserId = userId, FamilyMemberId = request.FamilyMemberId };
            db.PatientMedicalInfos.Add(info);
        }

        if (bloodType.IsSet)
        {
            info.BloodType = string.IsNullOrWhiteSpace(bloodType.Value) ? null : bloodType.Value.Trim().ToUpperInvariant();
        }

        if (allergies.IsSet)
        {
            info.Allergies = Clean(allergies.Value);
        }

        if (chronicConditions.IsSet)
        {
            info.ChronicConditions = Clean(chronicConditions.Value);
        }

        if (medications.IsSet)
        {
            info.Medications = Clean(medications.Value);
        }

        info.UpdatedAt = Now;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                "The medical info was changed by someone else. Reload and try again.",
                "تم تعديل المعلومات الطبية من شخص آخر. أعد التحميل وحاول مرة أخرى.");
        }

        LogAccess(MedicalRecordResource.MedicalInfo, userId, MedicalRecordAction.Updated, familyMemberId: request.FamilyMemberId, patientUserId: userId);
        await db.SaveChangesAsync(ct);
        return ToDto(info);
    }

    // ---- Dashboard: record entries -------------------------------------------------------------------------------

    public async Task<RecordDto> CreateRecordAsync(Guid userId, RecordInputDto request, CancellationToken ct)
    {
        await RequireRecordWriteAsync(ct);
        ValidateRecord(request);
        await RequirePatientAsync(userId, ct);
        var signedByGuardian = false;
        if (request.FamilyMemberId is { } member)
        {
            await RequireMemberAsync(userId, member, ct);
            // A consent for a child is signed by the guardian, whoever the form says. The server decides, not the client.
            signedByGuardian = request.Kind == RecordKind.Consent
                && await db.FamilyMembers.AnyAsync(f => f.Id == member && f.Relation == FamilyRelation.Child, ct);
        }

        Guid? doctorId = scope.IsDoctor ? current.DoctorId : null;
        if (request.AppointmentId is { } appointmentId)
        {
            var appointment = await scope.Appointments().AsNoTracking()
                .Where(a => a.Id == appointmentId && a.PatientUserId == userId)
                .Select(a => new { a.Slot!.DoctorId }).FirstOrDefaultAsync(ct)
                ?? throw ApiException.Validation("appointmentId", "This appointment is not one of yours.");
            // A consent belongs to the doctor who will carry out the appointment, not to whoever has the page open:
            // the appointment decides. Other kinds keep the acting doctor when a doctor is logged in.
            if (request.Kind == RecordKind.Consent || doctorId is null)
            {
                doctorId = appointment.DoctorId;
            }
        }

        var now = Now;
        var entry = new PatientRecordEntry
        {
            PatientUserId = userId,
            FamilyMemberId = request.FamilyMemberId,
            AppointmentId = request.AppointmentId,
            DoctorId = doctorId,
            ClinicId = scope.ClinicId,
            AuthorUserId = current.Id,
            Kind = request.Kind!.Value,
            Title = request.Title!.Trim(),
            Body = Clean(request.Body),
            VisibleToPatient = request.VisibleToPatient ?? false,
            SignedByGuardian = signedByGuardian,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.PatientRecordEntries.Add(entry);
        LogAccess(ResourceOf(entry.Kind), entry.Id, MedicalRecordAction.Created, entry);
        await db.SaveChangesAsync(ct);
        return (await ToRecordDtosAsync([entry], ct))[0];
    }

    public async Task<RecordDto> UpdateRecordAsync(Guid id, RecordInputDto request, CancellationToken ct)
    {
        await RequireRecordWriteAsync(ct);
        ValidateRecord(request);
        var entry = await LoadEditableAsync(id, ct);
        EnsureNotLocked(entry);
        entry.Kind = request.Kind!.Value;
        entry.Title = request.Title!.Trim();
        entry.Body = Clean(request.Body);
        entry.VisibleToPatient = request.VisibleToPatient ?? entry.VisibleToPatient;
        entry.UpdatedAt = Now;
        LogAccess(ResourceOf(entry.Kind), entry.Id, MedicalRecordAction.Updated, entry);
        await db.SaveChangesAsync(ct);
        return (await ToRecordDtosAsync([entry], ct))[0];
    }

    public async Task DeleteRecordAsync(Guid id, CancellationToken ct)
    {
        await RequireRecordWriteAsync(ct);
        var entry = await LoadEditableAsync(id, ct);
        EnsureNotLocked(entry);
        var file = entry.AttachmentFile;
        LogAccess(ResourceOf(entry.Kind), entry.Id, MedicalRecordAction.Deleted, entry);
        db.PatientRecordEntries.Remove(entry);
        await db.SaveChangesAsync(ct);
        if (file is not null)
        {
            await TryDeleteFileAsync(file);
        }
    }

    public async Task<string> UploadAttachmentAsync(Guid id, IFormFile? file, CancellationToken ct)
    {
        await RequireRecordWriteAsync(ct);
        var entry = await LoadEditableAsync(id, ct);
        EnsureNotLocked(entry);
        if (file is null || file.Length == 0)
        {
            throw ApiException.Validation("file", "A pdf, jpg, png or audio file is required.");
        }

        if (file.Length > MaxAttachmentBytes)
        {
            throw ApiException.Validation("file", "The file must be 10 MB or smaller.");
        }

        await using var stream = file.OpenReadStream();
        var header = new byte[16];
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
        var extension = Detect(header.AsSpan(0, read))
            ?? throw ApiException.Validation("file", "Only pdf, jpg, png, m4a, mp4, mp3, webm and ogg files are accepted.");
        RequireFileForKind(entry.Kind, extension);
        stream.Position = 0;

        var previous = entry.AttachmentFile;
        var key = await storage.SaveAsync($"{entry.Id:N}-{Guid.NewGuid():N}.{extension}", stream, ct);
        entry.AttachmentFile = key;
        entry.AttachmentContentType = ContentTypeOf(extension);
        entry.UpdatedAt = Now;
        LogAccess(
            MedicalRecordResource.Attachment,
            entry.Id,
            previous is null ? MedicalRecordAction.Uploaded : MedicalRecordAction.Replaced,
            entry);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch
        {
            await TryDeleteFileAsync(key);
            throw;
        }

        if (previous is not null)
        {
            await TryDeleteFileAsync(previous);
        }

        return DashboardUrl(entry.Id);
    }

    // The attachment of an entry in the caller's clinic, for staff and for doctors who have the patient in scope.
    public async Task<AttachmentFileResult> OpenDashboardAttachmentAsync(Guid id, CancellationToken ct)
    {
        var entry = await RecordQuery().FirstOrDefaultAsync(r => r.Id == id, ct) ?? throw ApiException.NotFound();
        if (!await scope.Appointments().AnyAsync(a => a.PatientUserId == entry.PatientUserId, ct))
        {
            throw ApiException.NotFound();
        }

        // Open first: a missing file must not be recorded as a download.
        var result = await OpenAsync(entry, ct);
        LogAccess(MedicalRecordResource.Attachment, entry.Id, MedicalRecordAction.Downloaded, entry);
        await db.SaveChangesAsync(ct);
        return result;
    }

    // The patient's own entry, only when the clinic shared it.
    public async Task<AttachmentFileResult> OpenMineAttachmentAsync(Guid id, CancellationToken ct)
    {
        var userId = current.Id;
        var entry = await db.PatientRecordEntries.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == id && r.PatientUserId == userId && r.VisibleToPatient, ct) ?? throw ApiException.NotFound();

        // The switch answers for the clinic that wrote the entry, the same as the list does.
        features.Require(FeatureKeys.PatientRecords, entry.ClinicId);
        var mine = await OpenAsync(entry, ct);
        LogAccess(MedicalRecordResource.Attachment, entry.Id, MedicalRecordAction.Downloaded, entry);
        await db.SaveChangesAsync(ct);
        return mine;
    }

    // The audit trail of one patient's record, newest first. Clinic admins only, and only for a patient the
    // caller's clinic already has in scope.
    public async Task<PagedResult<MedicalRecordAccessDto>> ListAccessAsync(Guid userId, PageRequest page, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.AccessLogView, ct);

        await RequirePatientAsync(userId, ct);
        var clinicId = scope.ClinicId;
        // Paged: the trail grows with every open of the record, so a patient seen for years can have
        // thousands of rows. Newest first, with the id as the tie-break so two pages never overlap.
        var query = db.MedicalRecordAccesses.AsNoTracking()
            .Where(a => a.ClinicId == clinicId && a.PatientUserId == userId);
        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderByDescending(a => a.CreatedAt).ThenBy(a => a.Id)
            .Skip(page.Skip).Take(page.PageSize)
            .Select(a => new MedicalRecordAccessDto(a.Id, a.Resource, a.ResourceId, a.ActorUserId, a.Actor!.FullName, a.Action, a.CreatedAt))
            .ToListAsync(ct);
        return new PagedResult<MedicalRecordAccessDto>(rows, page.Page, page.PageSize, total);
    }

    // Append-only audit row: who touched what in this patient's record, in which clinic, when.
    private void LogAccess(MedicalRecordResource resource, Guid resourceId, MedicalRecordAction action, PatientRecordEntry? entry = null, Guid? familyMemberId = null, Guid? clinicId = null, Guid? patientUserId = null) =>
        db.MedicalRecordAccesses.Add(new MedicalRecordAccess
        {
            ClinicId = entry?.ClinicId ?? clinicId ?? scope.ClinicId,
            PatientUserId = entry?.PatientUserId ?? patientUserId ?? current.Id,
            FamilyMemberId = entry?.FamilyMemberId ?? familyMemberId,
            Resource = resource,
            ResourceId = resourceId,
            ActorUserId = current.Id,
            Action = action,
            CreatedAt = Now,
        });

    // Prescriptions and consents are record entries too; the log names them for what they are.
    private static MedicalRecordResource ResourceOf(RecordKind kind) => kind switch
    {
        RecordKind.Consent => MedicalRecordResource.Consent,
        RecordKind.Prescription => MedicalRecordResource.Prescription,
        RecordKind.Attachment => MedicalRecordResource.Attachment,
        RecordKind.Xray => MedicalRecordResource.Attachment,
        _ => MedicalRecordResource.Entry,
    };

    // The database change is already saved when a file is removed, so a storage outage must not turn that into a 500.
    // The file is left behind (orphaned) and only its key is logged, never the exception text or the endpoint.
    private async Task TryDeleteFileAsync(string key)
    {
        try
        {
            await storage.DeleteAsync(key, CancellationToken.None);
        }
        catch (Exception)
        {
            log.LogWarning("Could not delete patient file {Key} from storage; it is orphaned.", key);
        }
    }

    private async Task<AttachmentFileResult> OpenAsync(PatientRecordEntry entry, CancellationToken ct)
    {
        var stream = entry.AttachmentFile is null ? null : await storage.OpenAsync(entry.AttachmentFile, ct);
        return stream is null
            ? throw ApiException.NotFound()
            : new AttachmentFileResult(stream, entry.AttachmentContentType ?? "application/octet-stream", entry.AttachmentFile!);
    }

    private string DashboardUrl(Guid id) => Absolute($"/api/v1/dashboard/records/{id}/attachment");

    private string PatientUrl(Guid id) => Absolute($"/api/v1/me/records/{id}/attachment");

    // Relative unless a public base URL is configured: the request's Host header is never trusted.
    private string Absolute(string path) => storageOptions.Value.PublicBaseUrl.TrimEnd('/') + path;

    // The type the file is served back as: a player needs audio/… to play it, and the browser records the note in
    // whichever container it likes (webm on Chrome, m4a on an iPhone), so the extension decides here.
    private static string ContentTypeOf(string extension) => extension switch
    {
        "pdf" => "application/pdf",
        "jpg" => "image/jpeg",
        "png" => "image/png",
        "m4a" => "audio/mp4",
        "mp3" => "audio/mpeg",
        "webm" => "audio/webm",
        "ogg" => "audio/ogg",
        _ => MediaTypeNames.Application.Octet,
    };

    // ---- Patient ---------------------------------------------------------------------------------------------------

    public async Task<MyRecordsDto> MineAsync(Guid? familyMemberId, CancellationToken ct)
    {
        var userId = current.Id;
        if (familyMemberId is { } member && !await db.FamilyMembers.AnyAsync(f => f.Id == member && f.OwnerUserId == userId && f.DeletedAt == null, ct))
        {
            throw ApiException.NotFound();
        }

        var entries = await db.PatientRecordEntries.AsNoTracking()
            .Where(r => r.PatientUserId == userId && r.VisibleToPatient && (familyMemberId == null || r.FamilyMemberId == familyMemberId))
            .OrderByDescending(r => r.CreatedAt).ThenBy(r => r.Id).ToListAsync(ct);

        var hadEntries = entries.Count > 0;
        // The switch answers for the clinic that wrote the entry, never for the caller: a patient belongs to no clinic,
        // so asking for the caller's clinic always fell back to the deployment default and shut the patient out of
        // records their own clinic had shared. An entry from a clinic that keeps patient records off is not shown.
        entries = entries.Where(e => features.IsEnabled(FeatureKeys.PatientRecords, e.ClinicId)).ToList();

        // Nothing shared yet: the clinic that knows the patient answers, in the same order the patient's own switches
        // use (the clinic that wrote a record, then the one that last saw them). Asking for a visit alone left a
        // patient whose visit kept no slot answering the deployment value, which is off, so /me/records answered 403
        // FEATURE_DISABLED to a patient whose own clinic keeps patient records on.
        if (!hadEntries)
        {
            // A clinic the patient has never been to answers for them: their last visit's, or the one that wrote a
            // record. A patient with neither has nothing to show and nothing to hide, so the answer is an empty list,
            // never a refusal: the deployment value must not shut a new patient out of a screen they can only fill
            // later.
            if (await PatientClinic.OfAsync(db, userId, ct) is { } own)
            {
                features.Require(FeatureKeys.PatientRecords, own);
            }
        }

        var doctorIds = entries.Where(e => e.DoctorId != null).Select(e => e.DoctorId!.Value).Distinct().ToList();
        var doctors = await db.Doctors.AsNoTracking().Where(d => doctorIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, ct);
        var info = await db.PatientMedicalInfos.AsNoTracking().FirstOrDefaultAsync(m => m.PatientUserId == userId && m.FamilyMemberId == familyMemberId, ct);
        // A patient can have entries in more than one clinic: one Viewed row per clinic (and family member) shown.
        // Nothing shown, nothing logged.
        foreach (var shown in entries.Select(e => (e.ClinicId, e.FamilyMemberId)).Distinct())
        {
            LogAccess(MedicalRecordResource.PatientRecord, userId, MedicalRecordAction.Viewed, familyMemberId: shown.FamilyMemberId, clinicId: shown.ClinicId);
        }

        if (entries.Count > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        return new MyRecordsDto(
            entries.Select(e => new PatientRecordDto(
                e.Id,
                e.FamilyMemberId,
                e.Kind,
                e.Title,
                e.Body,
                e.AttachmentFile is null ? null : PatientUrl(e.Id),
                e.DoctorId is { } d && doctors.TryGetValue(d, out var doctor) ? lang.Pick(doctor.NameAr, doctor.NameEn) : null,
                e.CreatedAt)).ToList(),
            info is null ? null : ToDto(info));
    }

    // ---- Helpers ---------------------------------------------------------------------------------------------------

    private IQueryable<PatientRecordEntry> RecordQuery()
    {
        var clinicId = scope.ClinicId;
        return db.PatientRecordEntries.AsNoTracking().Where(r => r.ClinicId == clinicId);
    }

    // The author or clinic staff may change an entry; other doctors may read it only.
    // Writing the record itself is the doctor's work. Reception and the clinic admin can read a patient's record and
    // its access log; the entries, their edits, their deletions and their files are written by a doctor.
    // Writing the medical file is the doctor's work, and the clinic's owner can hand it to someone else through his
    // permission matrix. The server asks that matrix rather than the role, so the dashboard's screens are not the rule.
    private async Task RequireRecordWriteAsync(CancellationToken ct) =>
        await permissions.RequireAsync(PermissionKeys.RecordsWrite, ct);

    private async Task<PatientRecordEntry> LoadEditableAsync(Guid id, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        var entry = await db.PatientRecordEntries.FirstOrDefaultAsync(r => r.Id == id && r.ClinicId == clinicId, ct) ?? throw ApiException.NotFound();
        if (scope.IsDoctor && entry.AuthorUserId != current.Id)
        {
            throw new ApiException(ErrorCodes.Forbidden);
        }

        return entry;
    }

    // A consent is locked once its signed image is attached: no edit, no delete, no replacing the file.
    private static void EnsureNotLocked(PatientRecordEntry entry)
    {
        if (entry.Kind == RecordKind.Consent && entry.AttachmentFile is not null)
        {
            throw new ApiException(ErrorCodes.RecordLocked);
        }
    }

    private async Task<User> RequirePatientAsync(Guid userId, CancellationToken ct)
    {
        var visible = await scope.Appointments().AnyAsync(a => a.PatientUserId == userId, ct);
        return visible
            ? await db.Users.AsNoTracking().FirstAsync(u => u.Id == userId, ct)
            : throw ApiException.NotFound();
    }

    private async Task RequireMemberAsync(Guid userId, Guid memberId, CancellationToken ct)
    {
        if (!await db.FamilyMembers.AnyAsync(f => f.Id == memberId && f.OwnerUserId == userId, ct))
        {
            throw ApiException.Validation("familyMemberId", "The family member does not belong to this patient.");
        }

        // A clinic only sees a family member it has actually seen: one with a booking in this clinic.
        if (!await scope.Appointments().AnyAsync(a => a.FamilyMemberId == memberId, ct))
        {
            throw ApiException.NotFound();
        }
    }

    private async Task<List<RecordDto>> ToRecordDtosAsync(IReadOnlyCollection<PatientRecordEntry> entries, CancellationToken ct)
    {
        var authorIds = entries.Select(e => e.AuthorUserId).Distinct().ToList();
        var authors = await db.Users.AsNoTracking().Where(u => authorIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        return entries.Select(e => new RecordDto(
            e.Id, e.PatientUserId, e.FamilyMemberId, e.AppointmentId, e.DoctorId, e.AuthorUserId, authors.GetValueOrDefault(e.AuthorUserId),
            e.Kind, e.Title, e.Body, e.AttachmentFile is null ? null : DashboardUrl(e.Id), e.VisibleToPatient, e.SignedByGuardian, e.CreatedAt, e.UpdatedAt)).ToList();
    }

    private static void ValidateRecord(RecordInputDto request) =>
        new ValidationErrors()
            .Require(request.Kind is not null, "kind", "kind must be Note, Diagnosis, Prescription, Attachment, Consent or VoiceNote.")
            .RequireText(request.Title, "title", 200)
            .RequireText(request.Body, "body", 8000, required: false)
            .ThrowIfAny();

    private static MedicalInfoDto ToDto(PatientMedicalInfo m) => new(m.FamilyMemberId, m.BloodType, m.Allergies, m.ChronicConditions, m.Medications, m.UpdatedAt);

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // One medical-info field as the body carried it: IsSet is false when the body left the field out altogether, which
    // is what keeps a partial save from erasing the rest. A JsonElement carries that apart from a JSON null: the model
    // binder leaves the field Undefined when it was not sent and Null when it was sent empty. No field here is required
    // by the schema (all four columns are nullable and the dashboard clears a box by sending null), so a null clears
    // instead of being refused.
    private readonly record struct MedicalInfoField(bool IsSet, string? Value)
    {
        public static MedicalInfoField Read(JsonElement json, string name, ValidationErrors errors) =>
            json.ValueKind switch
            {
                JsonValueKind.Undefined => default,
                JsonValueKind.Null => new MedicalInfoField(true, null),
                JsonValueKind.String => new MedicalInfoField(true, json.GetString()),
                _ => Unreadable(name, errors),
            };

        private static MedicalInfoField Unreadable(string name, ValidationErrors errors)
        {
            errors.Add(name, $"{name} must be a string.");
            return new MedicalInfoField(true, null);
        }
    }

    // Sniffs the file signature rather than trusting the client's content type. The audio containers are recognised
    // the same way: the first bytes say what the file is, whatever name the phone or the browser gave it.
    // The kind decides what may ride it (Ahmed, Dec 19, 2026): audio belongs on a voice note and nowhere else, and a voice
    // note takes audio only. Every other kind takes the documents, so an imaging entry can only end up with a jpg, a png
    // or a pdf.
    private static void RequireFileForKind(RecordKind kind, string extension)
    {
        var audio = extension is "m4a" or "mp3" or "webm" or "ogg";
        if (kind == RecordKind.VoiceNote)
        {
            if (!audio)
            {
                throw ApiException.Validation("file", "A voice note takes an audio file only: m4a, mp3, webm or ogg.");
            }

            return;
        }

        if (audio)
        {
            throw ApiException.Validation("file", "Audio belongs on a voice note. This entry takes a pdf, jpg or png.");
        }
    }

    private static string? Detect(ReadOnlySpan<byte> h)
    {
        if (h.Length >= 4 && h[0] == 0x25 && h[1] == 0x50 && h[2] == 0x44 && h[3] == 0x46)
        {
            return "pdf";
        }

        if (h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF)
        {
            return "jpg";
        }

        if (h.Length >= 8 && h[0] == 0x89 && h[1] == 0x50 && h[2] == 0x4E && h[3] == 0x47 && h[4] == 0x0D && h[5] == 0x0A && h[6] == 0x1A && h[7] == 0x0A)
        {
            return "png";
        }

        // An ISO base media file: the ftyp box sits at offset 4. An iPhone records a voice note as m4a here, and a
        // browser that hands back mp4 lands in the same box, so both are stored as m4a and served as audio/mp4.
        if (h.Length >= 8 && h[4] == (byte)'f' && h[5] == (byte)'t' && h[6] == (byte)'y' && h[7] == (byte)'p')
        {
            return "m4a";
        }

        if (h.Length >= 4 && h[0] == (byte)'O' && h[1] == (byte)'g' && h[2] == (byte)'g' && h[3] == (byte)'S')
        {
            return "ogg";
        }

        // EBML, the container WebM and Matroska share; Chrome's MediaRecorder writes it.
        if (h.Length >= 4 && h[0] == 0x1A && h[1] == 0x45 && h[2] == 0xDF && h[3] == 0xA3)
        {
            return "webm";
        }

        if (h.Length >= 3 && h[0] == (byte)'I' && h[1] == (byte)'D' && h[2] == (byte)'3')
        {
            return "mp3";
        }

        // A bare MPEG audio frame: eleven sync bits, which is how an mp3 without an ID3 tag starts.
        return h.Length >= 2 && h[0] == 0xFF && (h[1] & 0xE0) == 0xE0 ? "mp3" : null;
    }
}

[ApiController]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.PatientRecords)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class DashboardPatientsController(RecordsService records) : ControllerBase
{
    /// <summary>
    /// Patients with an appointment in the caller's scope. The total is in the <c>X-Total-Count</c> header.
    /// <c>doctorId</c> narrows it to the patients booked with, or seen by, that doctor.
    /// </summary>
    [HttpGet("api/v1/dashboard/patients")]
    [RequirePermission(PermissionKeys.PatientsView)]
    [ProducesResponseType(typeof(List<PatientListItemDto>), StatusCodes.Status200OK)]
    public async Task<List<PatientListItemDto>> List(string? search, Guid? doctorId, int? page, int? pageSize, CancellationToken ct)
    {
        var (items, total) = await records.ListPatientsAsync(search, doctorId, PageRequest.Create(page, pageSize), ct);
        Response.Headers["X-Total-Count"] = total.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return items;
    }

    /// <summary>Patient overview: family members, medical info, appointments and record entries. <c>familyMemberId</c> scopes it to one family member.</summary>
    [HttpGet("api/v1/dashboard/patients/{userId:guid}")]
    [RequirePermission(PermissionKeys.PatientsView)]
    [ProducesResponseType(typeof(PatientDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<PatientDetailDto> Get(Guid userId, Guid? familyMemberId, CancellationToken ct) => records.GetPatientAsync(userId, familyMemberId, ct);

    /// <summary>Create or replace the medical info of the patient (or of the family member in the body).</summary>
    [HttpPut("api/v1/dashboard/patients/{userId:guid}/medical-info")]
    [RequirePermission(PermissionKeys.MedicalInfoEdit)]
    [ProducesResponseType(typeof(MedicalInfoDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<MedicalInfoDto> SaveMedicalInfo(Guid userId, MedicalInfoInputDto request, CancellationToken ct) => records.SaveMedicalInfoAsync(userId, request, ct);

    /// <summary>Add a record entry (note, diagnosis, prescription, attachment). Hidden from the patient unless <c>visibleToPatient</c>.</summary>
    [HttpPost("api/v1/dashboard/patients/{userId:guid}/records")]
    [RequirePermission(PermissionKeys.RecordsWrite)]
    [ProducesResponseType(typeof(RecordDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CreateRecord(Guid userId, RecordInputDto request, CancellationToken ct)
    {
        var created = await records.CreateRecordAsync(userId, request, ct);
        return Created($"/api/v1/dashboard/records/{created.Id}", created);
    }

    /// <summary>Edit an entry (its author, or staff).</summary>
    [HttpPut("api/v1/dashboard/records/{id:guid}")]
    [RequirePermission(PermissionKeys.RecordsWrite)]
    [ProducesResponseType(typeof(RecordDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<RecordDto> UpdateRecord(Guid id, RecordInputDto request, CancellationToken ct) => records.UpdateRecordAsync(id, request, ct);

    /// <summary>Delete an entry (its author, or staff).</summary>
    [HttpDelete("api/v1/dashboard/records/{id:guid}")]
    [RequirePermission(PermissionKeys.RecordsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteRecord(Guid id, CancellationToken ct)
    {
        await records.DeleteRecordAsync(id, ct);
        return NoContent();
    }

    /// <summary>Attach a file (multipart field <c>file</c>; pdf, jpg, png, m4a, mp4, mp3, webm or ogg, at most 10 MB) to an entry.</summary>
    [HttpPut("api/v1/dashboard/records/{id:guid}/attachment")]
    [RequirePermission(PermissionKeys.RecordsWrite)]
    [Consumes("multipart/form-data")]
    [ProducesResponseType(typeof(AttachmentUrlDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<AttachmentUrlDto> UploadAttachment(Guid id, IFormFile? file, CancellationToken ct) =>
        new(await records.UploadAttachmentAsync(id, file, ct));

    /// <summary>Download the attachment (needs the bearer token; staff, or a doctor who has the patient in scope). The previous file is deleted when it is replaced.</summary>
    [HttpGet("api/v1/dashboard/records/{id:guid}/attachment")]
    [RequirePermission(PermissionKeys.PatientsView)]
    [Produces("application/pdf", "image/jpeg", "image/png", "audio/mp4", "audio/mpeg", "audio/webm", "audio/ogg")]
    [ProducesResponseType(typeof(FileResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadAttachment(Guid id, CancellationToken ct) => AttachmentResponse.Create(this, await records.OpenDashboardAttachmentAsync(id, ct));

    /// <summary>Who opened or changed a patient's medical record, newest first, one page at a time. Clinic admins only.</summary>
    [HttpGet("api/v1/dashboard/patients/{userId:guid}/access-log")]
    [RequirePermission(PermissionKeys.AccessLogView)]
    [ProducesResponseType(typeof(List<MedicalRecordAccessDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<List<MedicalRecordAccessDto>>> ListAccess(Guid userId, int? page, int? pageSize, CancellationToken ct)
    {
        var result = await records.ListAccessAsync(userId, PageRequest.Create(page, pageSize), ct);
        Response.Headers["X-Total-Count"] = result.TotalCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Ok(result.Items.ToList());
    }
}

[ApiController]
[Route("api/v1/me/records")]
[Authorize(Roles = Roles.Patient)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class MyRecordsController(RecordsService records) : ControllerBase
{
    /// <summary>Entries the clinic shared with me (<c>visibleToPatient</c>) plus my own medical info. <c>familyMemberId</c> scopes it to a family member.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(MyRecordsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<MyRecordsDto> Mine(Guid? familyMemberId, CancellationToken ct) => records.MineAsync(familyMemberId, ct);

    /// <summary>Download the attachment of an entry the clinic shared with me (needs the bearer token).</summary>
    [HttpGet("{id:guid}/attachment")]
    [Produces("application/pdf", "image/jpeg", "image/png", "audio/mp4", "audio/mpeg", "audio/webm", "audio/ogg")]
    [ProducesResponseType(typeof(FileResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadAttachment(Guid id, CancellationToken ct) => AttachmentResponse.Create(this, await records.OpenMineAttachmentAsync(id, ct));
}

internal static class AttachmentResponse
{
    public static IActionResult Create(ControllerBase controller, AttachmentFileResult file)
    {
        controller.Response.Headers.CacheControl = "private, no-store";
        controller.Response.Headers.XContentTypeOptions = "nosniff";
        // Range processing: an audio player seeks inside the note, and iOS plays nothing it can not range over.
        return controller.File(file.Content, file.ContentType, enableRangeProcessing: true);
    }
}
