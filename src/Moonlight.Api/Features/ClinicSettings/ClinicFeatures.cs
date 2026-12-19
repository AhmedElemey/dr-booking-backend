using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Team;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.ClinicSettings;

/// <summary>
/// One switch as the clinic sees it: what it is, whether the clinic has it on, and whether the platform set it (a pinned
/// switch is read-only for the clinic).
/// </summary>
public sealed record ClinicFeatureDto(string Key, bool Enabled, bool Pinned);

public sealed record UpdateClinicSwitchesDto(Dictionary<string, bool?> Features);

/// <summary>
/// The switches a clinic owns for itself. Only the dental parts are a clinic's to open and close (the chart, and the plan
/// and its installments once those exist); every other switch stays the platform's, and a platform key is refused here.
/// The console keeps its own control on top: it can still close a clinic's dental switches for the whole platform.
/// </summary>
public sealed class ClinicFeatureService(
    MoonlightDbContext db,
    DashboardScope scope,
    CurrentUser current,
    FeatureService features,
    ClinicFeatureOverrides overrides,
    TimeProvider clock)
{
    /// <summary>A clinic's own switches are the dental ones: a prefix, so a dental part added later is covered too.</summary>
    private static readonly string[] ClinicOwned = FeatureKeys.All.Where(k => k.StartsWith("dental", StringComparison.Ordinal)).ToArray();

    public async Task<List<ClinicFeatureDto>> ListAsync(CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        await scope.RequireClinicAdminAsync(ct);
        var pinned = await PinnedAsync(clinicId, ct);
        return ClinicOwned.Select(key => new ClinicFeatureDto(key, features.IsEnabled(key, clinicId), pinned.Contains(key))).ToList();
    }

    /// <summary>The clinic's switches the platform set: the clinic reads them but cannot change them.</summary>
    private async Task<HashSet<string>> PinnedAsync(Guid clinicId, CancellationToken ct) =>
        (await db.ClinicFeatureOverrides.AsNoTracking()
            .Where(o => o.ClinicId == clinicId && o.Pinned)
            .Select(o => o.Key)
            .ToListAsync(ct))
        .ToHashSet(StringComparer.Ordinal);

    public async Task<List<ClinicFeatureDto>> UpdateAsync(UpdateClinicSwitchesDto request, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        await scope.RequireClinicAdminAsync(ct);
        var changes = request.Features ?? [];
        var unknown = changes.Keys.Where(k => !FeatureKeys.All.Contains(k)).ToList();
        var notOurs = changes.Keys.Where(k => !ClinicOwned.Contains(k)).ToList();
        new ValidationErrors()
            .Require(unknown.Count == 0, "features", "unknown feature key: " + string.Join(", ", unknown))
            .Require(notOurs.Count == 0, "features", "this switch is the platform's, not the clinic's: " + string.Join(", ", notOurs))
            .ThrowIfAny();

        var rows = await db.ClinicFeatureOverrides.Where(o => o.ClinicId == clinicId).ToListAsync(ct);

        // The platform's own decision on a clinic switch stands: the clinic reads it and asks the platform to change it.
        var locked = rows
            .Where(o => o.Pinned && changes.TryGetValue(o.Key, out var wanted) && wanted != o.Enabled)
            .Select(o => o.Key)
            .ToList();
        if (locked.Count > 0)
        {
            throw new ApiException(ErrorCodes.FeatureLocked, extensions: new Dictionary<string, object?> { ["features"] = locked });
        }

        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var (key, value) in changes)
        {
            var row = rows.FirstOrDefault(o => o.Key == key);
            var before = row?.Enabled;

            // A switch the platform pinned is the platform's row: the clinic never writes it, not even to the value it
            // already has, so asking for that same value leaves the row and its pin exactly as they are.
            if (row is { Pinned: true })
            {
                continue;
            }

            if (value is null)
            {
                if (row is not null)
                {
                    db.ClinicFeatureOverrides.Remove(row);
                }
            }
            else if (row is null)
            {
                db.ClinicFeatureOverrides.Add(new ClinicFeatureOverride { ClinicId = clinicId, Key = key, Enabled = value.Value, Pinned = false, UpdatedAt = now });
            }
            else
            {
                row.Enabled = value.Value;
                row.UpdatedAt = now;
            }

            // A switch asked for the value it already has writes nothing; everything else is written down with both values.
            if (before != value)
            {
                db.ClinicAuditLog.Add(ClinicAudit.Record(
                    clinicId,
                    current.Id,
                    "feature",
                    clinicId,
                    "changed",
                    now,
                    before is null ? null : new { key, enabled = before },
                    new { key, enabled = value }));
            }
        }

        await db.SaveChangesAsync(ct);
        var remaining = await db.ClinicFeatureOverrides.AsNoTracking()
            .Where(o => o.ClinicId == clinicId)
            .ToDictionaryAsync(o => o.Key, o => o.Enabled, ct);
        overrides.SetLocal(clinicId, remaining);
        var pinned = await PinnedAsync(clinicId, ct);
        return ClinicOwned.Select(key => new ClinicFeatureDto(key, features.IsEnabled(key, clinicId), pinned.Contains(key))).ToList();
    }
}

[ApiController]
[Route("api/v1/dashboard/clinic/features")]
[Authorize(Roles = Roles.Dashboard)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class DashboardClinicFeaturesController(ClinicFeatureService clinicFeatures) : ControllerBase
{
    /// <summary>The dental switches this clinic owns, with the value in force for it. Clinic admin only.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(List<ClinicFeatureDto>), StatusCodes.Status200OK)]
    public Task<List<ClinicFeatureDto>> List(CancellationToken ct) => clinicFeatures.ListAsync(ct);

    /// <summary>
    /// Open or close the clinic's own dental switches. Clinic admin only; a platform switch, or one the platform does not
    /// know, is refused with 400. Every change leaves an audit row.
    /// </summary>
    [HttpPut]
    [ProducesResponseType(typeof(List<ClinicFeatureDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    public Task<List<ClinicFeatureDto>> Update(UpdateClinicSwitchesDto request, CancellationToken ct) =>
        clinicFeatures.UpdateAsync(request, ct);
}
