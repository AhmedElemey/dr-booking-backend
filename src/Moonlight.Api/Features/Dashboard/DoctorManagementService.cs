using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Insurance;
using Moonlight.Api.Features.Team;
using Moonlight.Api.Infrastructure;
using Moonlight.Api.Infrastructure.Storage;

namespace Moonlight.Api.Features.Dashboard;

public sealed class DoctorManagementService(
    MoonlightDbContext db,
    DashboardScope scope,
    CurrentUser current,
    TimeProvider clock,
    IPhotoStorage storage,
    InsuranceService insurance,
    ClinicFeatureOverrides overrides,
    ILogger<DoctorManagementService> logger)
{
    public const int MaxPhotoBytes = 2 * 1024 * 1024;

    // The index behind a doctor's public address. It is unique across every clinic, which is the whole point of the
    // name: the site routes on the address, so two rows can never share one.
    private const string SlugIndex = "ix_doctors_slug";

    public async Task<List<ManagedDoctorDto>> ListAsync(CancellationToken ct)
    {
        // The list is the clinic's team as it stands. A doctor whose user is no longer on this clinic keeps his row, his
        // services and every visit written under his name, but he is not on the team the screen works with.
        var doctors = await scope.Doctors().AsNoTracking()
            .Where(d => db.Memberships.Any(m => m.UserId == d.UserId && m.ClinicId == d.ClinicId))
            .OrderBy(d => d.NameEn).ThenBy(d => d.Id).ToListAsync(ct);
        var accepted = await insurance.AcceptedByDoctorAsync(doctors.Select(d => d.Id).ToList(), ct);
        return doctors.Select(d => ToDto(d, accepted.GetValueOrDefault(d.Id) ?? [])).ToList();
    }

    public async Task<ManagedDoctorDto> GetAsync(Guid id, CancellationToken ct)
    {
        var doctor = await scope.RequireDoctorAsync(id, ct);
        return await ToDtoAsync(doctor, ct);
    }

    /// <summary>
    /// Adds a doctor to the caller's own clinic, without the console. The clinic is the session's and is never read from
    /// the body, so an admin can only ever add to the clinic he administers. A phone that already belongs to a doctor is
    /// the same person joining a second clinic: one account, a new doctor row here, and nothing about his other clinic
    /// touched. A phone that belongs to a patient, to staff, or to a closed account is refused.
    /// </summary>
    public async Task<ManagedDoctorDto> CreateAsync(CreateManagedDoctorDto request, CancellationToken ct)
    {
        // The role is checked first, so reception and a doctor who does not administer the clinic are refused by role
        // rather than learning from a 400 what the body should have said.
        await scope.RequireClinicAdminAsync(ct);
        var clinicId = scope.ClinicId;

        var errors = new ValidationErrors()
            .RequireName(request.NameAr, "nameAr", 200)
            .RequireText(request.NameEn, "nameEn", 200, required: false)
            .Require(request.SpecialtyId is not null, "specialtyId", "specialtyId is required.")
            .Require(request.ConsultationFeeEgp is null or (>= 0 and <= 1_000_000), "consultationFeeEgp", "consultationFeeEgp must be a non-negative amount.");
        var phone = PhoneNumber.TryNormalize(request.Phone, out var normalized) ? normalized : null;
        errors.Require(phone is not null, "phone", "Enter a valid Egyptian mobile number, for example 01012345678.");
        errors.ThrowIfAny();

        // Every specialty is on the list, including the ones no doctor works in yet: the platform is for all of them.
        if (!await db.Specialties.AnyAsync(s => s.Id == request.SpecialtyId, ct))
        {
            throw ApiException.Validation("specialtyId", "Unknown specialty.");
        }

        // The dashboard form has one name field: until someone fills the other language in, the doctor's name is the
        // same in both, which is what the public site and the printed sheets then show.
        var nameAr = request.NameAr!.Trim();
        var nameEn = string.IsNullOrWhiteSpace(request.NameEn) ? nameAr : request.NameEn.Trim();

        var existing = await db.Users.FirstOrDefaultAsync(u => u.Phone == phone, ct);
        if (existing is not null)
        {
            // A phone that already has an account is a person the clinic is adding, not a duplicate. A patient is not a
            // doctor, and a staff account is not a doctor account, so neither is turned into one silently.
            if (existing.Role != UserRole.Doctor || !existing.IsActive)
            {
                throw new ApiException(ErrorCodes.PhoneInUse);
            }

            if (await db.Memberships.AnyAsync(m => m.UserId == existing.Id && m.ClinicId == clinicId, ct))
            {
                throw new ApiException(ErrorCodes.MembershipExists);
            }
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var user = existing ?? new User { Phone = phone!, FullName = nameAr, Role = UserRole.Doctor, CreatedAt = now };
        if (existing is null)
        {
            db.Users.Add(user);
        }

        // A doctor the clinic took off the team keeps his row (his services, his visits and his public address are all
        // his), so adding him back is the same row coming back rather than a second one for the same person. His address
        // stays as it was: patients and printed sheets already carry it.
        var doctor = existing is null
            ? null
            : await db.Doctors.FirstOrDefaultAsync(d => d.UserId == user.Id && d.ClinicId == clinicId, ct);
        var restored = doctor is not null;
        if (doctor is null)
        {
            doctor = new Doctor
            {
                UserId = user.Id,
                ClinicId = clinicId,
                Slug = await UniqueSlugAsync(nameEn, ct),
                NameAr = nameAr,
                NameEn = nameEn,
                CreatedAt = now,
            };
            db.Doctors.Add(doctor);
        }

        doctor.SpecialtyId = request.SpecialtyId!.Value;
        doctor.NameAr = nameAr;
        doctor.NameEn = nameEn;
        doctor.ConsultationFeeEgp = request.ConsultationFeeEgp;
        // He is on the clinic's team from now, and the public site waits for the admin to publish him: a doctor who
        // appeared on the site the moment someone typed his number would take bookings nobody arranged.
        doctor.IsPublished = false;

        db.Memberships.Add(new Membership { UserId = user.Id, ClinicId = clinicId, Role = UserRole.Doctor, IsClinicAdmin = false, CreatedAt = now });

        db.ClinicAuditLog.Add(ClinicAudit.Record(clinicId, current.Id, ClinicAudit.DoctorEntity, doctor.Id, restored ? "doctor.restored" : "doctor.created", now, after: new
        {
            userId = user.Id,
            nameAr,
            nameEn,
            specialtyId = doctor.SpecialtyId,
            consultationFeeEgp = doctor.ConsultationFeeEgp,
            isPublished = doctor.IsPublished,
            existingAccount = existing is not null,
            restored,
        }));

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation(SlugIndex))
        {
            // The address is one address across the platform, so two admins in two clinics adding the same name at the
            // same moment collide on it although neither is on the other's team. The loser takes an address of its own
            // and writes once more: this is a second row in a second clinic, not a membership that already exists.
            doctor.Slug = await RandomSlugAsync(ct);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException again) when (again.IsUniqueViolation(SlugIndex))
            {
                throw new ApiException(ErrorCodes.InternalError);
            }
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // Two admins adding the same number at once: the loser of the race is told which row it collided with.
            throw new ApiException(existing is null ? ErrorCodes.PhoneInUse : ErrorCodes.MembershipExists);
        }

        // The same rule the console follows: a clinic's first doctor decides whether it has the dental chart, and a dentist
        // opens it (Ahmed, Dec 19, 2026). A clinic that already had a doctor keeps what it has, and a switch the platform
        // pinned is never reopened.
        var firstDoctor = !await db.Doctors.AnyAsync(d => d.ClinicId == clinicId && d.Id != doctor.Id, ct);
        var chart = await db.ClinicFeatureOverrides
            .FirstOrDefaultAsync(o => o.ClinicId == clinicId && o.Key == FeatureKeys.DentalChart, ct);
        if (firstDoctor && chart is not null && !chart.Pinned && chart.Enabled != ReferenceData.IsDentalSpecialty(doctor.SpecialtyId))
        {
            chart.Enabled = ReferenceData.IsDentalSpecialty(doctor.SpecialtyId);
            chart.UpdatedAt = clock.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(ct);
        }

        await overrides.RefreshAsync(ct);
        return await ToDtoAsync(doctor, ct);
    }


    public async Task<ManagedDoctorDto> UpdateAsync(Guid id, UpdateDoctorDto request, CancellationToken ct)
    {
        // The clinic admin edits the whole profile. A doctor edits his own row, and only his bio and specialty (his photo
        // has its own route); his fee and the rest belong to the clinic. Reception views and does not edit. All of this
        // runs before the body is validated, so a refused caller learns nothing from a 400.
        // The role is checked first, so reception is refused by role (403) rather than learning from a 404 whether the
        // id exists; a doctor then reaches only his own row.
        // The doctor-scoped rule is for a doctor acting as one. The doctor who administers the clinic manages the
        // clinic's doctors the way any other admin does: fees, publishing and the rest.
        var actsAsDoctor = scope.IsDoctor && !scope.IsClinicAdmin;
        if (!actsAsDoctor)
        {
            await scope.RequireClinicAdminAsync(ct);
        }

        var doctor = await scope.RequireDoctorAsync(id, ct);
        if (actsAsDoctor)
        {
            EnsureDoctorEditsOnlyHisOwnWords(doctor, request);
        }

        // Publishing puts him on the public site, where patients book him. A doctor who is off the clinic's team has
        // nobody working his diary, so the row stays for the history and cannot go back up until he is added again.
        if (request.IsPublished == true && !await HasMembershipAsync(doctor, ct))
        {
            throw new ApiException(ErrorCodes.DoctorNotOnClinic);
        }

        var errors = new ValidationErrors()
            .RequireText(request.NameAr, "nameAr", 200)
            .RequireText(request.NameEn, "nameEn", 200)
            .RequireText(request.BioAr, "bioAr", 4000, required: false)
            .RequireText(request.BioEn, "bioEn", 4000, required: false)
            .Require(request.SpecialtyId is not null, "specialtyId", "specialtyId is required.")
            .Require(request.YearsExperience is null or (>= 0 and <= 80), "yearsExperience", "yearsExperience must be between 0 and 80.")
            .Require(request.ConsultationFeeEgp is null or (>= 0 and <= 1_000_000), "consultationFeeEgp", "consultationFeeEgp must be a non-negative amount.");
        errors.ThrowIfAny();

        if (!await db.Specialties.AnyAsync(s => s.Id == request.SpecialtyId, ct))
        {
            throw ApiException.Validation("specialtyId", "Unknown specialty.");
        }

        doctor.NameAr = request.NameAr!.Trim();
        doctor.NameEn = request.NameEn!.Trim();
        doctor.BioAr = Clean(request.BioAr);
        doctor.BioEn = Clean(request.BioEn);
        doctor.YearsExperience = request.YearsExperience;
        doctor.ConsultationFeeEgp = request.ConsultationFeeEgp;
        doctor.SpecialtyId = request.SpecialtyId!.Value;
        doctor.IsPublished = request.IsPublished ?? doctor.IsPublished;
        doctor.OffersVideo = request.OffersVideo ?? doctor.OffersVideo;
        doctor.ShowPrices = request.ShowPrices ?? doctor.ShowPrices;
        await db.SaveChangesAsync(ct);
        return await ToDtoAsync(doctor, ct);
    }

    // What a doctor may change about himself: his bio, his specialty, and whether his prices show. The fee, his name, his
    // years and whether he is published are the clinic's; a form that sends them back unchanged is not a change and passes.
    private static void EnsureDoctorEditsOnlyHisOwnWords(Doctor doctor, UpdateDoctorDto request)
    {
        // The fee and the years are compared as they arrive, null included: leaving them out would otherwise clear the
        // value the clinic set, which is a change like any other.
        var refused =
            request.ConsultationFeeEgp != doctor.ConsultationFeeEgp
            || request.YearsExperience != doctor.YearsExperience
            || (request.NameAr is { } ar && ar.Trim() != doctor.NameAr)
            || (request.NameEn is { } en && en.Trim() != doctor.NameEn)
            || (request.IsPublished is { } published && published != doctor.IsPublished)
            || (request.OffersVideo is { } video && video != doctor.OffersVideo);
        if (refused)
        {
            throw new ApiException(ErrorCodes.Forbidden, "A doctor may change his bio and his specialty. His fee and the rest of his profile are the clinic admin's.");
        }
    }

    public async Task<string> UploadPhotoAsync(Guid id, IFormFile? file, string baseUrl, CancellationToken ct)
    {
        // The photo is part of the doctor's row, so it follows the rule the rest of the row already follows: the clinic
        // admin changes any doctor's, a doctor changes only his own, and reception, which works the diary, is refused
        // by role before it learns whether the id exists (Ahmed, Dec 20, 2026).
        await EnsureMayManagePhotoAsync(ct);
        var doctor = await scope.RequireDoctorAsync(id, ct);
        if (file is null || file.Length == 0)
        {
            throw ApiException.Validation("file", "An image file is required.");
        }

        if (file.Length > MaxPhotoBytes)
        {
            throw ApiException.Validation("file", "The image must be 2 MB or smaller.");
        }

        await using var stream = file.OpenReadStream();
        var header = new byte[12];
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
        var extension = ImageSignature.Detect(header.AsSpan(0, read))
            ?? throw ApiException.Validation("file", "Only jpeg, png and webp images are accepted.");
        stream.Position = 0;

        var previousUrl = doctor.PhotoUrl;
        var path = await storage.SaveAsync($"{doctor.Id:N}-{Guid.NewGuid():N}.{extension}", stream, ct);
        doctor.PhotoUrl = baseUrl.TrimEnd('/') + path;
        await db.SaveChangesAsync(ct);

        // The row points at the new file now, so the one it replaced is dead weight in the bucket: delete it after the save
        // so a failed delete can never cost the doctor the photo that is showing.
        if (!string.IsNullOrWhiteSpace(previousUrl) && !string.Equals(previousUrl, doctor.PhotoUrl, StringComparison.Ordinal))
        {
            try
            {
                await storage.DeleteAsync(PhotoRequest.PublicFolder, previousUrl, ct);
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "The replaced photo {PreviousPhotoUrl} of doctor {DoctorId} was left in storage.", previousUrl, doctor.Id);
            }
        }

        return doctor.PhotoUrl;
    }

    // The photo belongs to the doctor's own page: the clinic admin edits any doctor's, a doctor edits his own (the
    // doctor-scoped RequireDoctorAsync already narrows a doctor to his own row), and reception gets 403.
    private async Task EnsureMayManagePhotoAsync(CancellationToken ct)
    {
        var actsAsDoctor = scope.IsDoctor && !scope.IsClinicAdmin;
        if (!actsAsDoctor)
        {
            await scope.RequireClinicAdminAsync(ct);
        }
    }

    /// <summary>
    /// Takes the doctor's photo off his page and out of the bucket: the row stops pointing at it and the file it
    /// pointed at is deleted, not left behind as an orphan. Deleting a photo there is none of is not an error.
    /// </summary>
    public async Task<string?> DeletePhotoAsync(Guid id, CancellationToken ct)
    {
        // The same gate the upload takes: the clinic admin removes any doctor's photo, a doctor his own, reception 403.
        await EnsureMayManagePhotoAsync(ct);
        var doctor = await scope.RequireDoctorAsync(id, ct);
        var previousUrl = doctor.PhotoUrl;
        if (string.IsNullOrWhiteSpace(previousUrl))
        {
            return null;
        }

        doctor.PhotoUrl = null;
        await db.SaveChangesAsync(ct);

        // The row no longer points at the file, so the file is dead weight in the bucket. The delete runs after the
        // save, and a storage outage is logged rather than turned into an error: the photo is off the page either way.
        try
        {
            await storage.DeleteAsync(PhotoRequest.PublicFolder, previousUrl, ct);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "The deleted photo {PreviousPhotoUrl} of doctor {DoctorId} was left in storage.", previousUrl, doctor.Id);
        }

        return null;
    }

    // ---- Services ---------------------------------------------------------------------------------------------

    public async Task<List<ManagedServiceDto>> ListServicesAsync(Guid doctorId, CancellationToken ct)
    {
        await scope.RequireDoctorAsync(doctorId, ct);
        var services = await db.Services.AsNoTracking().Where(s => s.DoctorId == doctorId)
            .OrderBy(s => s.DurationMinutes).ThenBy(s => s.NameEn).ThenBy(s => s.Id).ToListAsync(ct);
        return services.Select(ToDto).ToList();
    }

    public async Task<ManagedServiceDto> CreateServiceAsync(Guid doctorId, ServiceInputDto request, CancellationToken ct)
    {
        // A service carries a duration and a price: the clinic admin's call, not every staff member's.
        await scope.RequireClinicAdminAsync(ct);
        await scope.RequireDoctorAsync(doctorId, ct);
        ValidateService(request);
        var clinicId = await db.Doctors.Where(d => d.Id == doctorId).Select(d => d.ClinicId).FirstAsync(ct);
        var service = new Service { ClinicId = clinicId, DoctorId = doctorId, NameAr = "", NameEn = "" };
        Apply(service, request);
        db.Services.Add(service);
        await db.SaveChangesAsync(ct);
        return ToDto(service);
    }

    public async Task<ManagedServiceDto> UpdateServiceAsync(Guid doctorId, Guid serviceId, ServiceInputDto request, CancellationToken ct)
    {
        // A service carries a duration and a price: the clinic admin's call, not every staff member's.
        await scope.RequireClinicAdminAsync(ct);
        await scope.RequireDoctorAsync(doctorId, ct);
        ValidateService(request);
        var service = await db.Services.FirstOrDefaultAsync(s => s.Id == serviceId && s.DoctorId == doctorId, ct) ?? throw ApiException.NotFound();
        Apply(service, request);
        await db.SaveChangesAsync(ct);
        return ToDto(service);
    }

    // Services are never hard-deleted (appointments may reference them).
    public async Task DeactivateServiceAsync(Guid doctorId, Guid serviceId, CancellationToken ct)
    {
        // A service carries a duration and a price: the clinic admin's call, not every staff member's.
        await scope.RequireClinicAdminAsync(ct);
        await scope.RequireDoctorAsync(doctorId, ct);
        var service = await db.Services.FirstOrDefaultAsync(s => s.Id == serviceId && s.DoctorId == doctorId, ct) ?? throw ApiException.NotFound();
        service.IsActive = false;
        await db.SaveChangesAsync(ct);
    }

    private static void ValidateService(ServiceInputDto request) =>
        new ValidationErrors()
            .RequireText(request.NameAr, "nameAr", 200)
            .RequireText(request.NameEn, "nameEn", 200)
            .Require(
                request.DurationMinutes is >= Service.MinDurationMinutes and <= Service.MaxDurationMinutes,
                "durationMinutes",
                $"durationMinutes must be between {Service.MinDurationMinutes} and {Service.MaxDurationMinutes}.")
            .Require(request.PriceEgp is null or (>= 0 and <= 1_000_000), "priceEgp", "priceEgp must be a non-negative amount.")
            .ThrowIfAny();

    private static void Apply(Service service, ServiceInputDto request)
    {
        service.NameAr = request.NameAr!.Trim();
        service.NameEn = request.NameEn!.Trim();
        service.DurationMinutes = request.DurationMinutes!.Value;
        service.PriceEgp = request.PriceEgp;
        service.IsActive = request.IsActive ?? service.IsActive;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private Task<bool> HasMembershipAsync(Doctor doctor, CancellationToken ct) =>
        db.Memberships.AnyAsync(m => m.UserId == doctor.UserId && m.ClinicId == doctor.ClinicId, ct);

    // A doctor's public address is his name in Latin letters. The dashboard form usually carries the Arabic name only,
    // and an Arabic name has no Latin letters to build an address from: those doctors all came out as "doctor", so the
    // address now carries a short piece of the doctor's own id instead, which is unique by construction.
    private async Task<string> UniqueSlugAsync(string name, CancellationToken ct)
    {
        var baseSlug = Slug.From(name);
        if (string.Equals(baseSlug, "doctor", StringComparison.Ordinal))
        {
            return await RandomSlugAsync(ct);
        }

        // A doctor whose name another clinic already uses takes the next free number: the same doctor working at two
        // clinics is the normal case, so his second row gets an address of its own instead of colliding with his first.
        var slug = baseSlug;
        for (var n = 2; await SlugTakenAsync(slug, ct); n++)
        {
            slug = $"{baseSlug}-{n}";
        }

        return slug;
    }

    // An address with a short piece of a fresh id in it, for a name that has no Latin letters to build one from and for
    // the moment two admins pick the same name at once.
    private async Task<string> RandomSlugAsync(CancellationToken ct)
    {
        string slug;
        do
        {
            slug = $"doctor-{Guid.NewGuid().ToString("N")[..6]}";
        }
        while (await SlugTakenAsync(slug, ct));

        return slug;
    }

    // The address index is unique across every clinic, so this check reads every clinic's doctors. A check that saw only
    // the session's own clinic let a name another clinic already used reach the database, and the insert answered the
    // admin with MEMBERSHIP_EXISTS for a membership that did not exist.
    private Task<bool> SlugTakenAsync(string slug, CancellationToken ct) =>
        db.Doctors.IgnoreQueryFilters().AnyAsync(d => d.Slug == slug, ct);

    private async Task<ManagedDoctorDto> ToDtoAsync(Doctor d, CancellationToken ct)
    {
        var accepted = await insurance.AcceptedByDoctorAsync([d.Id], ct);
        return ToDto(d, accepted.GetValueOrDefault(d.Id) ?? []);
    }

    private static ManagedDoctorDto ToDto(Doctor d, IReadOnlyList<InsuranceProviderRefDto> accepted) => new(
        d.Id, d.ClinicId, d.UserId, d.SpecialtyId, d.Slug, d.NameAr, d.NameEn, d.BioAr, d.BioEn, d.PhotoUrl, d.YearsExperience, d.ConsultationFeeEgp, d.IsPublished, d.OffersVideo, accepted, d.ShowPrices);

    private static ManagedServiceDto ToDto(Service s) => new(s.Id, s.NameAr, s.NameEn, s.DurationMinutes, s.PriceEgp, s.IsActive);
}
