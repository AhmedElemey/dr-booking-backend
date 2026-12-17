using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Insurance;
using Moonlight.Api.Infrastructure;
using Moonlight.Api.Infrastructure.Storage;

namespace Moonlight.Api.Features.Dashboard;

public sealed class DoctorManagementService(MoonlightDbContext db, DashboardScope scope, IPhotoStorage storage, InsuranceService insurance, ILogger<DoctorManagementService> logger)
{
    public const int MaxPhotoBytes = 2 * 1024 * 1024;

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

    private async Task<ManagedDoctorDto> ToDtoAsync(Doctor d, CancellationToken ct)
    {
        var accepted = await insurance.AcceptedByDoctorAsync([d.Id], ct);
        return ToDto(d, accepted.GetValueOrDefault(d.Id) ?? []);
    }

    private static ManagedDoctorDto ToDto(Doctor d, IReadOnlyList<InsuranceProviderRefDto> accepted) => new(
        d.Id, d.ClinicId, d.UserId, d.SpecialtyId, d.Slug, d.NameAr, d.NameEn, d.BioAr, d.BioEn, d.PhotoUrl, d.YearsExperience, d.ConsultationFeeEgp, d.IsPublished, d.OffersVideo, accepted, d.ShowPrices);

    private static ManagedServiceDto ToDto(Service s) => new(s.Id, s.NameAr, s.NameEn, s.DurationMinutes, s.PriceEgp, s.IsActive);
}
