using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Favorites;

/// <summary>One saved doctor, in the shape a card needs. The fee follows the same rule the public catalog uses.</summary>
public sealed record FavoriteDoctorDto(
    Guid DoctorId,
    string Slug,
    string Name,
    string? PhotoUrl,
    string SpecialtyName,
    string ClinicSlug,
    string ClinicName,
    decimal? ConsultationFeeEgp,
    DateTime SavedAt);

public sealed class FavoriteService(MoonlightDbContext db, CurrentUser current, Language lang, TimeProvider clock, FeatureService features)
{
    /// <summary>
    /// The caller's own favourites, newest first. A doctor who is no longer published (or whose clinic or account is
    /// closed) stays in the table but is not returned, so the list never shows a doctor nobody can book.
    /// </summary>
    public async Task<List<FavoriteDoctorDto>> ListAsync(CancellationToken ct)
    {
        features.Require(FeatureKeys.FavoriteDoctors);
        var userId = current.Id;
        var rows = await db.FavoriteDoctors.AsNoTracking()
            .Include(f => f.Doctor!).ThenInclude(d => d.Specialty)
            .Include(f => f.Doctor!).ThenInclude(d => d.Clinic)
            .Include(f => f.Doctor!).ThenInclude(d => d.User)
            .Where(f => f.PatientUserId == userId)
            .OrderByDescending(f => f.CreatedAt).ThenBy(f => f.Id)
            .ToListAsync(ct);

        return rows
            .Where(f => f.Doctor is { IsPublished: true, Clinic.IsActive: true, User.IsActive: true })
            .Select(ToDto)
            .ToList();
    }

    /// <summary>Saving a doctor twice is one row, not an error: the second call answers with the row that is already there.</summary>
    public async Task<FavoriteDoctorDto> AddAsync(Guid doctorId, CancellationToken ct)
    {
        features.Require(FeatureKeys.FavoriteDoctors);
        var userId = current.Id;
        var doctor = await db.Doctors.AsNoTracking()
            .Include(d => d.Specialty).Include(d => d.Clinic).Include(d => d.User)
            .FirstOrDefaultAsync(d => d.Id == doctorId, ct) ?? throw ApiException.NotFound();
        // A doctor nobody can book is not something to save: the same rule the list applies when it hides him.
        if (!doctor.IsPublished || doctor.Clinic is not { IsActive: true } || doctor.User is not { IsActive: true })
        {
            throw ApiException.NotFound();
        }

        var favorite = await db.FavoriteDoctors.FirstOrDefaultAsync(f => f.PatientUserId == userId && f.DoctorId == doctorId, ct);
        if (favorite is null)
        {
            favorite = new FavoriteDoctor { PatientUserId = userId, DoctorId = doctorId, CreatedAt = clock.GetUtcNow().UtcDateTime };
            db.FavoriteDoctors.Add(favorite);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation())
            {
                // Two taps at once: the row the other request wrote is the answer.
                db.Entry(favorite).State = EntityState.Detached;
                favorite = await db.FavoriteDoctors.FirstAsync(f => f.PatientUserId == userId && f.DoctorId == doctorId, ct);
            }
        }

        return ToDto(favorite, doctor);
    }

    /// <summary>Removing a favourite that is not there is not an error: the list ends up without it either way.</summary>
    public async Task RemoveAsync(Guid doctorId, CancellationToken ct)
    {
        features.Require(FeatureKeys.FavoriteDoctors);
        var userId = current.Id;
        await db.FavoriteDoctors.Where(f => f.PatientUserId == userId && f.DoctorId == doctorId).ExecuteDeleteAsync(ct);
    }

    private FavoriteDoctorDto ToDto(FavoriteDoctor f) => ToDto(f, f.Doctor!);

    private FavoriteDoctorDto ToDto(FavoriteDoctor f, Doctor d) => new(
        d.Id,
        d.Slug,
        lang.Pick(d.NameAr, d.NameEn),
        d.PhotoUrl,
        lang.Pick(d.Specialty!.NameAr, d.Specialty.NameEn),
        d.Clinic!.Slug,
        lang.Pick(d.Clinic.NameAr, d.Clinic.NameEn),
        ShowFee(d) ? d.ConsultationFeeEgp : null,
        f.CreatedAt);

    // The public catalog's own rule: the doctor's fee shows only while he shows his prices and his clinic shows prices.
    private bool ShowFee(Doctor d) => d.ShowPrices && features.IsEnabled(FeatureKeys.PublicPrices, d.ClinicId);
}

[ApiController]
[Route("api/v1/me/favorites")]
[Authorize(Roles = Roles.Patient)]
[RequireFeature(FeatureKeys.FavoriteDoctors)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class FavoritesController(FavoriteService favorites) : ControllerBase
{
    /// <summary>The caller's favourite doctors, newest first. A doctor who is no longer published is not listed.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(List<FavoriteDoctorDto>), StatusCodes.Status200OK)]
    public Task<List<FavoriteDoctorDto>> List(CancellationToken ct) => favorites.ListAsync(ct);

    /// <summary>Save a doctor. Saving the same doctor twice answers with the row already saved.</summary>
    [HttpPost("{doctorId:guid}")]
    [ProducesResponseType(typeof(FavoriteDoctorDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<FavoriteDoctorDto> Add(Guid doctorId, CancellationToken ct) => favorites.AddAsync(doctorId, ct);

    /// <summary>Remove a doctor from the caller's favourites.</summary>
    [HttpDelete("{doctorId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Remove(Guid doctorId, CancellationToken ct)
    {
        await favorites.RemoveAsync(doctorId, ct);
        return NoContent();
    }
}
