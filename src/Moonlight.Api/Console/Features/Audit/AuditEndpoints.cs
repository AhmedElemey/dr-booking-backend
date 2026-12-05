using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Console.Features.Audit;

public sealed record AuditDto(Guid Id, DateTime At, string Actor, string Action, Guid? ClinicId, JsonElement Details);

public static class AuditEndpoints
{
    public static void MapAudit(this RouteGroupBuilder api) =>
        api.MapGet("audit", async (MoonlightDbContext db, Guid? clinicId, int? page, int? pageSize, CancellationToken ct) =>
        {
            var request = PageRequest.Create(page, pageSize);
            var query = db.ConsoleAuditEntries.AsNoTracking();
            if (clinicId is { } id)
            {
                query = query.Where(a => a.ClinicId == id);
            }

            return await query.OrderByDescending(a => a.At).ToPagedAsync(
                request,
                rows => Task.FromResult<IReadOnlyList<AuditDto>>(rows
                    .Select(a => new AuditDto(a.Id, a.At, a.Actor, a.Action, a.ClinicId, JsonDocument.Parse(a.DetailsJson).RootElement.Clone()))
                    .ToList()),
                ct);
        }).WithTags("Audit");
}
