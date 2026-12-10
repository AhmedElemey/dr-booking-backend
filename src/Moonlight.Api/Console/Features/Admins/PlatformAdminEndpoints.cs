using Moonlight.Api.Common;

namespace Moonlight.Api.Console.Features.Admins;

/// <summary>One console account as the console lists it. The password hash and the authenticator secret never leave the database.</summary>
public sealed record PlatformAdminDto(
    Guid Id,
    string? Email,
    string Phone,
    string? FullName,
    bool IsActive,
    DateTime CreatedAt,
    DateTime? AuthenticatorEnabledAt,
    int RecoveryCodesLeft);

/// <summary>The console accounts, and which of them is asking: the list marks "you" and offers no switch on that row.</summary>
public sealed record PlatformAdminsDto(IReadOnlyList<PlatformAdminDto> Admins, Guid CurrentAdminId);

/// <summary>A new console account: it signs in with this password, then sets up its own authenticator at that sign-in.</summary>
public sealed record CreatePlatformAdminRequest(string? Email, string? Phone, string? FullName, string? Password);

public static class PlatformAdminEndpoints
{
    public static void MapPlatformAdmins(this RouteGroupBuilder api)
    {
        var admins = api.MapGroup("admins").WithTags("Super admins");

        admins.MapGet("", (CurrentUser current, PlatformAdminService service, CancellationToken ct) =>
            service.ListAsync(current.Id, ct));

        admins.MapPost("", async (CreatePlatformAdminRequest request, CurrentUser current, PlatformAdminService service, CancellationToken ct) =>
        {
            var created = await service.CreateAsync(request, current.Id, ct);
            return Results.Created($"/api/v1/console/admins/{created.Id}", created);
        });

        admins.MapPost("{id:guid}/deactivate", (Guid id, CurrentUser current, PlatformAdminService service, CancellationToken ct) =>
            service.SetActiveAsync(id, false, current.Id, ct));

        admins.MapPost("{id:guid}/activate", (Guid id, CurrentUser current, PlatformAdminService service, CancellationToken ct) =>
            service.SetActiveAsync(id, true, current.Id, ct));
    }
}
