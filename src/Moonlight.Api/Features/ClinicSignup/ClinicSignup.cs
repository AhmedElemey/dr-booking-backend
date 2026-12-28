using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Places;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.ClinicSignup;

/// <summary>
/// The public "register your clinic" form. Nothing exists until a platform admin approves the request: no clinic, no
/// account and no doctor row, and no message is sent (CS1, issue #290).
/// </summary>
public sealed record ClinicSignupDto(
    string? DoctorNameAr,
    string? DoctorNameEn,
    string? Phone,
    Guid? SpecialtyId,
    string? ClinicNameAr,
    string? ClinicNameEn,
    Guid? GovernorateId,
    Guid? CityId,
    string? SyndicateNumber,
    string? Note = null);

/// <summary>The one answer the form ever gets: the same for a new phone, a phone with an account and a phone with a request already under review.</summary>
public sealed record ClinicSignupReceivedDto(bool Received);

public sealed class ClinicSignupService(MoonlightDbContext db, FeatureService features, PlacesService places, TimeProvider clock)
{
    public async Task SubmitAsync(ClinicSignupDto request, CancellationToken ct)
    {
        // Off means the form is not open, and the refusal says which switch it is.
        features.Require(FeatureKeys.ClinicSignup);

        var errors = new ValidationErrors();
        errors.RequireName(request.DoctorNameAr, "doctorNameAr", 200);
        errors.RequireName(request.DoctorNameEn, "doctorNameEn", 200);
        errors.RequireName(request.ClinicNameAr, "clinicNameAr", 200);
        errors.RequireName(request.ClinicNameEn, "clinicNameEn", 200);
        // Arabic-Indic and Persian digits are the same number, and the number is digits only: three to twenty of them.
        var syndicateNumber = PhoneNumber.LatinDigits(request.SyndicateNumber);
        errors.Require(
            syndicateNumber.Length is >= 3 and <= 20 && syndicateNumber.All(char.IsAsciiDigit),
            "syndicateNumber",
            "syndicateNumber must be 3 to 20 digits.");
        errors.Require(
            string.IsNullOrWhiteSpace(request.Note) || request.Note.Trim().Length <= 1000,
            "note",
            "note must be at most 1000 characters.");
        errors.Require(PhoneNumber.TryNormalize(request.Phone, out _), "phone", "phone must be an Egyptian mobile number.");
        errors.Require(request.SpecialtyId is not null, "specialtyId", "specialtyId is required.");
        errors.ThrowIfAny();

        if (!await db.Specialties.AnyAsync(s => s.Id == request.SpecialtyId, ct))
        {
            throw ApiException.Validation("specialtyId", "specialtyId is not one of the platform's specialties.");
        }

        // The city has to be one of the platform's active cities, in the governorate the form chose.
        var place = await places.ResolveAsync(request.GovernorateId, request.CityId, null, null, ct);
        if (place is null)
        {
            throw ApiException.Validation("cityId", "Choose a governorate and city from the platform's list.");
        }

        PhoneNumber.TryNormalize(request.Phone, out var phone);
        var now = clock.GetUtcNow().UtcDateTime;

        // A request already under review for this number changes nothing: the form answers exactly as it does for a new
        // one, so the answer never tells anyone whether a number is known here.
        if (await db.ClinicSignupRequests.AnyAsync(r => r.Phone == phone && r.Status == ClinicSignupStatus.Pending, ct))
        {
            return;
        }

        db.ClinicSignupRequests.Add(new ClinicSignupRequest
        {
            DoctorNameAr = request.DoctorNameAr!.Trim(),
            DoctorNameEn = request.DoctorNameEn!.Trim(),
            Phone = phone,
            SpecialtyId = request.SpecialtyId!.Value,
            ClinicNameAr = request.ClinicNameAr!.Trim(),
            ClinicNameEn = request.ClinicNameEn!.Trim(),
            GovernorateId = place.Governorate.Id,
            CityId = place.City.Id,
            SyndicateNumber = syndicateNumber,
            Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
            Status = ClinicSignupStatus.Pending,
            CreatedAt = now,
        });

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // Another request for the same number was saved at the same moment: the unique index keeps one, and the
            // form still answers the same way.
            db.ChangeTracker.Clear();
        }
    }
}

[ApiController]
[Route("api/v1/clinic-signups")]
[AllowAnonymous]
[Produces(MediaTypeNames.Application.Json)]
public class ClinicSignupController(ClinicSignupService signups) : ControllerBase
{
    /// <summary>
    /// A doctor asks the platform to open a clinic. The same answer every time; no account, no clinic and no message.
    /// Refused while the <c>clinicSignup</c> switch is off (403 FEATURE_DISABLED) and rate limited by phone and address.
    /// </summary>
    [HttpPost]
    [ProducesResponseType(typeof(ClinicSignupReceivedDto), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Submit(ClinicSignupDto request, CancellationToken ct)
    {
        await signups.SubmitAsync(request, ct);
        return Accepted(new ClinicSignupReceivedDto(true));
    }
}
