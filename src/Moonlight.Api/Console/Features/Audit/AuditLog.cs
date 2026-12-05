using System.Text.Json;

using Moonlight.Api.Console.Domain;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Console.Features.Audit;

/// <summary>Stages an audit row on the same DbContext so it commits atomically with the write it describes.</summary>
public sealed class AuditLog(MoonlightDbContext db, TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public void Add(string actor, string action, Guid? clinicId, object? details = null) =>
        db.ConsoleAuditEntries.Add(new ConsoleAuditEntry
        {
            Id = Guid.NewGuid(),
            At = clock.GetUtcNow().UtcDateTime,
            Actor = actor,
            Action = action,
            ClinicId = clinicId,
            DetailsJson = JsonSerializer.Serialize(details ?? new { }, Json),
        });
}
