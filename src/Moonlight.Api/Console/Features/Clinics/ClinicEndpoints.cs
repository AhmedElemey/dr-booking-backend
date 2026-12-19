using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Features.Admin;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Console.Features.Clinics;

/// <summary>
/// A clinic in the console is a row in the clinic's own table. The console reads and writes it through the same service
/// the admin API uses, so there is one set of rules, one set of feature overrides and one audit trail. Nothing here
/// provisions a repository, creates a key or runs a job: a clinic is a row and its switches are rows next to it.
/// </summary>
public static class ClinicEndpoints
{
    public static void MapClinics(this RouteGroupBuilder api)
    {
        var clinics = api.MapGroup("clinics").WithTags("Clinics");

        clinics.MapGet("", (AdminService admin, int? page, int? pageSize, string? q, bool? isActive, CancellationToken ct) =>
            admin.ListClinicsAsync(PageRequest.Create(page, pageSize), q, isActive, ct));

        // What a new clinic's city and governorate may be, and which governorate each city sits in. The console offers
        // these as lists instead of free text (QA C-02): a city typed by hand was only refused after submit, and the
        // same town typed two ways split the patient search.
        // The list is read from the platform's place table now (item 13): a city the console added is offered here the
        // moment it exists, and a city it switched off is not. The console's new form reads /console/places for the ids;
        // this shape stays for the form that still sends names.
        clinics.MapGet("reference", async (MoonlightDbContext db, CancellationToken ct) =>
        {
            var governorates = await db.Governorates.AsNoTracking()
                .Where(g => g.IsActive)
                .OrderBy(g => g.SortOrder).ThenBy(g => g.NameEn)
                .ToListAsync(ct);
            var cities = await db.Cities.AsNoTracking()
                .Where(c => c.IsActive)
                .OrderBy(c => c.SortOrder).ThenBy(c => c.NameEn)
                .ToListAsync(ct);
            var byId = governorates.ToDictionary(g => g.Id, g => g.NameEn);
            return new ClinicReferenceDto(
                cities.Where(c => byId.ContainsKey(c.GovernorateId))
                    .Select(c => new CityReferenceDto(c.NameEn, byId[c.GovernorateId]))
                    .ToList(),
                governorates.Select(g => g.NameEn).ToList());
        });

        // One clinic's own row: the clinic page reads it by id instead of scanning the first hundred (QA C-17, C-18).
        clinics.MapGet("{id:guid}", (Guid id, AdminService admin, CancellationToken ct) =>
            admin.GetClinicAsync(id, ct));

        clinics.MapGet("{id:guid}/features", (Guid id, AdminService admin, CancellationToken ct) =>
            admin.GetFeaturesAsync(id, ct));

        clinics.MapPut("{id:guid}/features", (Guid id, UpdateClinicFeaturesDto request, AdminService admin, CancellationToken ct) =>
            admin.UpdateFeaturesAsync(id, request, ct));

        clinics.MapPost("", async (CreateClinicDto request, AdminService admin, CancellationToken ct) =>
        {
            var created = await admin.CreateClinicAsync(request, ct);
            return Results.Created($"/api/v1/console/clinics/{created.Id}", created);
        });

        // Correcting a clinic's own row: a wrong phone, a wrong address or a city the platform does not serve used to
        // stay that way for good, because the console could only change switches and suspension (QA C-19).
        clinics.MapPut("{id:guid}", (Guid id, CreateClinicDto request, AdminService admin, CancellationToken ct) =>
            admin.UpdateClinicAsync(id, request, ct));

        clinics.MapPost("{id:guid}/suspend", (Guid id, AdminService admin, CancellationToken ct) =>
            admin.SetClinicActiveAsync(id, false, ct));

        clinics.MapPost("{id:guid}/activate", (Guid id, AdminService admin, CancellationToken ct) =>
            admin.SetClinicActiveAsync(id, true, ct));
    }
}

/// <summary>A city a clinic may be in, with the governorate it sits in.</summary>
public sealed record CityReferenceDto(string Name, string Region);

/// <summary>The platform's approved cities and governorates, for the console's clinic form.</summary>
public sealed record ClinicReferenceDto(IReadOnlyList<CityReferenceDto> Cities, IReadOnlyList<string> Regions);
