using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Auth;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Team;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Records;

/// <summary>
/// The clinic's own patient list: people it wrote down, next to the patients it has seen. A row here is a name and a phone
/// and nothing more. It never links to an account and never opens a file: the records, the medical info and the
/// attachments keep their visit-based rule in <see cref="RecordsService"/>.
/// </summary>
public sealed class ClinicRosterService(MoonlightDbContext db, CurrentUser current, DashboardScope scope, TimeProvider clock)
{
    /// <summary>
    /// Takes one person off the clinic's list. Only that row goes: the person's account, visits, file and money are not
    /// this list's to touch. The audit row carries the source only: no name, no phone.
    /// </summary>
    public async Task RemoveAsync(Guid rosterId, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        var row = await db.ClinicPatients.FirstOrDefaultAsync(r => r.Id == rosterId && r.ClinicId == clinicId, ct)
            ?? throw ApiException.NotFound();
        db.ClinicPatients.Remove(row);
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            clinicId, current.Id, ClinicAudit.ClinicPatientEntity, row.Id, ClinicAudit.ClinicPatientRemovedAction,
            clock.GetUtcNow().UtcDateTime,
            before: new { source = row.Source.ToString() }));
        await db.SaveChangesAsync(ct);
    }
}

[ApiController]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.PatientImport)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class DashboardRosterController(ClinicRosterService roster) : ControllerBase
{
    /// <summary>Take one person off the clinic's own patient list. Clinic admin only; nothing else about the person changes.</summary>
    [HttpDelete("api/v1/dashboard/patients/roster/{rosterId:guid}")]
    [Authorize(Policy = ClinicAdminPolicy.Name)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Remove(Guid rosterId, CancellationToken ct)
    {
        await roster.RemoveAsync(rosterId, ct);
        return NoContent();
    }
}
