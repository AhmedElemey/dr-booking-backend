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
    /// How many doctors one patient may keep. A list this long is already more than anyone books from, and the cap is
    /// what keeps a runaway client from writing rows nobody reads. Hidden favourites count: they still hold the slot.
    /// </summary>
    public const int MaxPerPatient = 100;

    /// <summary>
    /// The caller's own favourites, newest first. A doctor who is no longer published (or whose clinic or account is
    /// closed) stays in the table but is not returned, so the list never shows a doctor nobody can book.
    /// The clinic's switch does not filter it: a clinic that turns favourites off stops new saves, while a doctor already
    /// saved stays in sight, so the patient can still book him or remove him.
    /// </summary>
    public async Task<List<FavoriteDoctorDto>> ListAsync(CancellationToken ct)
    {
        var userId = current.Id;
        var rows = await db.FavoriteDoctors.AsNoTracking()
            .Where(f => f.PatientUserId == userId)
            .OrderByDescending(f => f.CreatedAt).ThenBy(f => f.Id)
            .ToListAsync(ct);
        if (rows.Count == 0)
        {
            return [];
        }

        var doctors = await DoctorsAsync(rows.Select(f => f.DoctorId).ToList(), ct);
        return rows
            .Where(f => doctors.TryGetValue(f.DoctorId, out var d) && IsBookable(d))
            .Select(f => ToDto(f, doctors[f.DoctorId]))
            .ToList();
    }

    /// <summary>
    /// The doctors behind the rows, read without the clinic filter: a favourite is platform-wide, so a patient's clinic
    /// scope must not hide a doctor he saved from another clinic. The clinic filter is put back by hand, as
    /// <see cref="IsBookable"/>, which is the same answer the public catalog gives.
    /// </summary>
    private async Task<Dictionary<Guid, Doctor>> DoctorsAsync(List<Guid> doctorIds, CancellationToken ct) =>
        await db.Doctors.IgnoreQueryFilters().AsNoTracking()
            .Include(d => d.Specialty).Include(d => d.Clinic).Include(d => d.User)
            .Where(d => doctorIds.Contains(d.Id))
            .ToDictionaryAsync(d => d.Id, ct);

    private static bool IsBookable(Doctor d) => d.IsPublished && d.Clinic is { IsActive: true } && d.User is { IsActive: true };

    /// <summary>The doctor's own clinic allows its patients to save its doctors. Only a new save asks, and it asks with the doctor's clinic id.</summary>
    private bool SavesAllowed(Doctor d) => features.IsEnabled(FeatureKeys.FavoriteDoctors, d.ClinicId);

    /// <summary>Saving a doctor twice is one row, not an error: the second call answers with the row that is already there.</summary>
    public async Task<FavoriteDoctorDto> AddAsync(Guid doctorId, CancellationToken ct)
    {
        var userId = current.Id;
        var doctors = await DoctorsAsync([doctorId], ct);
        if (!doctors.TryGetValue(doctorId, out var doctor) || !IsBookable(doctor))
        {
            throw ApiException.NotFound();
        }

        // The switch belongs to the doctor's own clinic: it means "patients may save this clinic's doctors". Asking for
        // it without a clinic (the deployment default) answered for the wrong thing on a multi-clinic platform, so a
        // clinic that had it on was refused while its own doctors showed the heart.
        if (!SavesAllowed(doctor))
        {
            throw ApiException.FeatureDisabled(FeatureKeys.FavoriteDoctors);
        }

        var favorite = await db.FavoriteDoctors.FirstOrDefaultAsync(f => f.PatientUserId == userId && f.DoctorId == doctorId, ct);
        if (favorite is null)
        {
            // A doctor already saved is answered with its row, so the cap only counts a row that would be new.
            if (await db.FavoriteDoctors.CountAsync(f => f.PatientUserId == userId, ct) >= MaxPerPatient)
            {
                throw new ApiException(ErrorCodes.FavoritesFull);
            }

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

    /// <summary>
    /// Removing a doctor the caller has not saved is a 404, the same answer every other patient route gives for a row
    /// that is not the caller's: a client that removes twice is told the second one found nothing.
    /// </summary>
    public async Task RemoveAsync(Guid doctorId, CancellationToken ct)
    {
        // Never gated by the switch: turning favourites off must not trap a patient with a list he cannot clear, and a
        // removed doctor must stay removable whatever his clinic's switch says now.
        var userId = current.Id;
        var deleted = await db.FavoriteDoctors.Where(f => f.PatientUserId == userId && f.DoctorId == doctorId).ExecuteDeleteAsync(ct);
        if (deleted == 0)
        {
            throw ApiException.NotFound();
        }
    }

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
// No class-level [RequireFeature] here: that filter answers from the deployment default, which on a multi-clinic
// platform is not any clinic's answer. It was the actual cause of B17 - the route refused with FEATURE_DISABLED before
// the action ran, even for a clinic that had the switch on. The service asks the doctor's own clinic on a save; the list
// and the removal are never gated, so a patient always sees what he saved and can always clear it.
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
