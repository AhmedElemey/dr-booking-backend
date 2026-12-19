using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Console.Features.Audit;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Auth;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Places;

/// <summary>
/// The platform's own place list: the 27 governorates of Egypt and the cities and markaz inside each one. A clinic points
/// at a city here instead of carrying free text, and the same list is what the console's forms offer and what the site
/// and the app will name in the patient's language (item 13). The console owns the list; every change is audited.
/// </summary>
public sealed class PlacesService(MoonlightDbContext db, CurrentUser current, AuditLog audit)
{
    /// <summary>Every governorate with its cities, in the order the console and the forms show them.</summary>
    public async Task<List<GovernorateDto>> AllAsync(CancellationToken ct)
    {
        var governorates = await db.Governorates.AsNoTracking()
            .OrderBy(g => g.SortOrder).ThenBy(g => g.NameEn).ToListAsync(ct);
        var cities = await db.Cities.AsNoTracking()
            .OrderBy(c => c.SortOrder).ThenBy(c => c.NameEn).ToListAsync(ct);
        return governorates
            .Select(g => new GovernorateDto(
                g.Id,
                g.Code,
                g.NameAr,
                g.NameEn,
                g.SortOrder,
                g.IsActive,
                cities.Where(c => c.GovernorateId == g.Id)
                    .Select(c => new CityDto(c.Id, c.GovernorateId, c.NameAr, c.NameEn, c.SortOrder, c.IsActive))
                    .ToList()))
            .ToList();
    }

    /// <summary>One governorate with its cities, for the answer to a create or an edit.</summary>
    public async Task<GovernorateDto> GetAsync(Guid id, CancellationToken ct)
    {
        var governorates = await AllAsync(ct);
        return governorates.FirstOrDefault(g => g.Id == id) ?? throw ApiException.NotFound();
    }

    public async Task<GovernorateDto> CreateGovernorateAsync(SaveGovernorateDto request, CancellationToken ct)
    {
        var code = NormalizeCode(request.Code ?? request.NameEn);
        var errors = new ValidationErrors()
            .RequireText(request.NameAr, "nameAr", 100)
            .RequireText(request.NameEn, "nameEn", 100)
            .Require(code.Length is > 0 and <= 40, "code", "code must be between 1 and 40 characters.");
        if (code.Length > 0 && await db.Governorates.AnyAsync(g => g.Code == code, ct))
        {
            errors.Add("code", "A governorate with this code already exists.");
        }

        errors.ThrowIfAny();
        var governorate = new Governorate
        {
            Code = code,
            NameAr = request.NameAr!.Trim(),
            NameEn = request.NameEn!.Trim(),
            SortOrder = request.SortOrder ?? 0,
            IsActive = request.IsActive ?? true,
        };
        db.Governorates.Add(governorate);
        audit.Add(await ActorAsync(ct), "place.governorate.created", null, new
        {
            governorate.Id,
            governorate.Code,
            governorate.NameAr,
            governorate.NameEn,
        });
        await db.SaveChangesAsync(ct);
        return new GovernorateDto(governorate.Id, governorate.Code, governorate.NameAr, governorate.NameEn, governorate.SortOrder, governorate.IsActive, []);
    }

    public async Task<GovernorateDto> UpdateGovernorateAsync(Guid id, SaveGovernorateDto request, CancellationToken ct)
    {
        var governorate = await db.Governorates.FirstOrDefaultAsync(g => g.Id == id, ct) ?? throw ApiException.NotFound();
        var code = request.Code is null ? governorate.Code : NormalizeCode(request.Code);
        var errors = new ValidationErrors()
            .RequireText(request.NameAr, "nameAr", 100)
            .RequireText(request.NameEn, "nameEn", 100)
            .Require(code.Length is > 0 and <= 40, "code", "code must be between 1 and 40 characters.");
        if (code != governorate.Code && await db.Governorates.AnyAsync(g => g.Code == code, ct))
        {
            errors.Add("code", "A governorate with this code already exists.");
        }

        errors.ThrowIfAny();
        var before = new { governorate.Code, governorate.NameAr, governorate.NameEn, governorate.SortOrder, governorate.IsActive };
        governorate.Code = code;
        governorate.NameAr = request.NameAr!.Trim();
        governorate.NameEn = request.NameEn!.Trim();
        governorate.SortOrder = request.SortOrder ?? governorate.SortOrder;
        governorate.IsActive = request.IsActive ?? governorate.IsActive;
        audit.Add(await ActorAsync(ct), "place.governorate.updated", null, new
        {
            before,
            after = new { governorate.Code, governorate.NameAr, governorate.NameEn, governorate.SortOrder, governorate.IsActive },
        });
        await db.SaveChangesAsync(ct);
        return await GetAsync(id, ct);
    }

    public async Task<CityDto> CreateCityAsync(SaveCityDto request, CancellationToken ct)
    {
        var errors = new ValidationErrors()
            .RequireText(request.NameAr, "nameAr", 100)
            .RequireText(request.NameEn, "nameEn", 100)
            .Require(request.GovernorateId is not null, "governorateId", "governorateId is required.");
        var governorate = request.GovernorateId is { } governorateId
            ? await db.Governorates.AsNoTracking().FirstOrDefaultAsync(g => g.Id == governorateId, ct)
            : null;
        errors.Require(governorate is not null, "governorateId", "governorateId must be a governorate of the platform.");
        if (governorate is not null && await CityNameTakenAsync(governorate.Id, request.NameEn!, null, ct))
        {
            errors.Add("nameEn", "This governorate already has a city with this English name.");
        }

        errors.ThrowIfAny();
        var city = new City
        {
            GovernorateId = governorate!.Id,
            NameAr = request.NameAr!.Trim(),
            NameEn = request.NameEn!.Trim(),
            SortOrder = request.SortOrder ?? 0,
            IsActive = request.IsActive ?? true,
        };
        db.Cities.Add(city);
        audit.Add(await ActorAsync(ct), "place.city.created", null, new
        {
            city.Id,
            city.GovernorateId,
            city.NameAr,
            city.NameEn,
        });
        await db.SaveChangesAsync(ct);
        return new CityDto(city.Id, city.GovernorateId, city.NameAr, city.NameEn, city.SortOrder, city.IsActive);
    }

    public async Task<CityDto> UpdateCityAsync(Guid id, SaveCityDto request, CancellationToken ct)
    {
        var city = await db.Cities.FirstOrDefaultAsync(c => c.Id == id, ct) ?? throw ApiException.NotFound();
        var errors = new ValidationErrors()
            .RequireText(request.NameAr, "nameAr", 100)
            .RequireText(request.NameEn, "nameEn", 100);
        var governorateId = request.GovernorateId ?? city.GovernorateId;
        var governorate = await db.Governorates.AsNoTracking().FirstOrDefaultAsync(g => g.Id == governorateId, ct);
        errors.Require(governorate is not null, "governorateId", "governorateId must be a governorate of the platform.");
        if (governorate is not null && await CityNameTakenAsync(governorate.Id, request.NameEn!, city.Id, ct))
        {
            errors.Add("nameEn", "This governorate already has a city with this English name.");
        }

        errors.ThrowIfAny();
        var before = new { city.GovernorateId, city.NameAr, city.NameEn, city.SortOrder, city.IsActive };
        city.GovernorateId = governorate!.Id;
        city.NameAr = request.NameAr!.Trim();
        city.NameEn = request.NameEn!.Trim();
        city.SortOrder = request.SortOrder ?? city.SortOrder;
        city.IsActive = request.IsActive ?? city.IsActive;
        audit.Add(await ActorAsync(ct), "place.city.updated", null, new
        {
            before,
            after = new { city.GovernorateId, city.NameAr, city.NameEn, city.SortOrder, city.IsActive },
        });
        await db.SaveChangesAsync(ct);
        return new CityDto(city.Id, city.GovernorateId, city.NameAr, city.NameEn, city.SortOrder, city.IsActive);
    }

    /// <summary>
    /// The place a clinic sits in: from the ids the console sends, or, for a form that still sends names, from the names
    /// it sent. Null when nothing matched or when the city is not in the governorate named, and the caller turns that
    /// into a validation error instead of a clinic in the wrong governorate.
    /// </summary>
    public async Task<PlacePair?> ResolveAsync(Guid? governorateId, Guid? cityId, string? governorateName, string? cityName, CancellationToken ct)
    {
        Governorate? governorate = null;
        if (governorateId is { } wanted)
        {
            governorate = await db.Governorates.AsNoTracking().FirstOrDefaultAsync(g => g.Id == wanted, ct);
        }
        else if (!string.IsNullOrWhiteSpace(governorateName))
        {
            var name = governorateName.Trim();
            governorate = await db.Governorates.AsNoTracking()
                .FirstOrDefaultAsync(g => EF.Functions.ILike(g.NameEn, name) || g.NameAr == name, ct);
        }

        City? city = null;
        if (cityId is { } wantedCity)
        {
            city = await db.Cities.AsNoTracking().FirstOrDefaultAsync(c => c.Id == wantedCity, ct);
        }
        else if (!string.IsNullOrWhiteSpace(cityName))
        {
            var name = cityName.Trim();
            var matches = await db.Cities.AsNoTracking()
                .Where(c => EF.Functions.ILike(c.NameEn, name) || c.NameAr == name)
                .ToListAsync(ct);
            // A town name that exists in more than one governorate is only ambiguous when the form did not name one.
            city = governorate is null
                ? matches.Count == 1 ? matches[0] : null
                : matches.FirstOrDefault(c => c.GovernorateId == governorate.Id);
        }

        if (city is not null && governorate is null)
        {
            governorate = await db.Governorates.AsNoTracking().FirstOrDefaultAsync(g => g.Id == city.GovernorateId, ct);
        }

        if (city is null || governorate is null || city.GovernorateId != governorate.Id)
        {
            return null;
        }

        return new PlacePair(governorate, city);
    }

    private Task<bool> CityNameTakenAsync(Guid governorateId, string nameEn, Guid? except, CancellationToken ct)
    {
        var wanted = nameEn.Trim().ToLowerInvariant();
        return db.Cities.AnyAsync(
            c => c.GovernorateId == governorateId
                && c.NameEn.ToLower() == wanted
                && (except == null || c.Id != except),
            ct);
    }

    private static string NormalizeCode(string? value) =>
        string.Join('-', (value ?? "").Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private async Task<string> ActorAsync(CancellationToken ct) =>
        await db.Users.AsNoTracking().Where(u => u.Id == current.Id).Select(u => u.Email).FirstOrDefaultAsync(ct)
        ?? current.Id.ToString();
}

/// <summary>The governorate and the city a clinic sits in, as the platform's list has them.</summary>
public sealed record PlacePair(Governorate Governorate, City City);
