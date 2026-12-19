using Moonlight.Api.Features.Places;

namespace Moonlight.Api.Console.Features.Places;

/// <summary>
/// The console's place list. The platform ships all 27 governorates with their cities and markaz as seed data, and this
/// is where a town is added, renamed or switched off afterwards: a new city is a row, not a deployment.
/// </summary>
public static class PlaceEndpoints
{
    public static void MapPlaces(this RouteGroupBuilder api)
    {
        var places = api.MapGroup("places").WithTags("Places");

        places.MapGet("", async (PlacesService service, CancellationToken ct) =>
            new PlacesDto(await service.AllAsync(ct)));

        places.MapGet("{id:guid}", (Guid id, PlacesService service, CancellationToken ct) => service.GetAsync(id, ct));

        places.MapPost("governorates", async (SaveGovernorateDto request, PlacesService service, CancellationToken ct) =>
        {
            var created = await service.CreateGovernorateAsync(request, ct);
            return Results.Created($"/api/v1/console/places/{created.Id}", created);
        });

        places.MapPut("governorates/{id:guid}", (Guid id, SaveGovernorateDto request, PlacesService service, CancellationToken ct) =>
            service.UpdateGovernorateAsync(id, request, ct));

        places.MapPost("cities", async (SaveCityDto request, PlacesService service, CancellationToken ct) =>
        {
            var created = await service.CreateCityAsync(request, ct);
            return Results.Created($"/api/v1/console/places/cities/{created.Id}", created);
        });

        places.MapPut("cities/{id:guid}", (Guid id, SaveCityDto request, PlacesService service, CancellationToken ct) =>
            service.UpdateCityAsync(id, request, ct));
    }
}
