using Moonlight.Api.Common;

namespace Moonlight.Api.Console.Features.Platform;

/// <summary>The product name the console shows. It used to carry a provisioning mode; the console provisions nothing.</summary>
public sealed record PlatformDto(string Name);

public static class PlatformEndpoints
{
    public static void MapPlatform(this RouteGroupBuilder api) =>
        api.MapGet("platform", (ClinicConfig clinic) => new PlatformDto(clinic.Name.En))
            .AllowAnonymous()
            .WithTags("Platform");
}
