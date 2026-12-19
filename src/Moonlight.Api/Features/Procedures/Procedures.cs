using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Auth;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Permissions;
using Moonlight.Api.Features.Team;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Procedures;

public sealed record ProcedureDto(Guid Id, string NameAr, string NameEn, decimal PriceEgp, bool IsActive, int SortOrder);

/// <summary>
/// What the clinic sends for one treatment. Every field is optional on update so a change to the price does not have to
/// repeat the names, and a field the body leaves out keeps its stored value.
/// </summary>
public sealed record ProcedureInputDto(string? NameAr, string? NameEn, decimal? PriceEgp, bool? IsActive, int? SortOrder);

/// <summary>
/// The clinic's own price list: one price per treatment for the whole clinic. The doctor reads it, the clinic admin
/// changes it (Ahmed, Dec 19, 2026), and every change is written down in the clinic's audit trail.
/// </summary>
public sealed class ProcedureService(MoonlightDbContext db, CurrentUser current, DashboardScope scope, PermissionService permissions, TimeProvider clock)
{
    public async Task<List<ProcedureDto>> ListAsync(CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        var rows = await db.ClinicProcedures.AsNoTracking()
            .Where(p => p.ClinicId == clinicId)
            .OrderBy(p => p.SortOrder)
            .ThenBy(p => p.NameAr)
            .ThenBy(p => p.Id)
            .ToListAsync(ct);
        return rows.Select(ToDto).ToList();
    }

    public async Task<ProcedureDto> CreateAsync(ProcedureInputDto request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.ProceduresEdit, ct);
        var clinicId = scope.ClinicId;
        var (nameAr, nameEn, price) = Validate(request, creating: true);
        var now = clock.GetUtcNow().UtcDateTime;
        var procedure = new ClinicProcedure
        {
            ClinicId = clinicId,
            NameAr = nameAr!,
            NameEn = nameEn!,
            PriceEgp = price!.Value,
            IsActive = request.IsActive ?? true,
            SortOrder = request.SortOrder ?? 0,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.ClinicProcedures.Add(procedure);
        db.ClinicAuditLog.Add(ClinicAudit.Record(clinicId, current.Id, ClinicAudit.ProcedureEntity, procedure.Id, "created", now, after: ToDto(procedure)));
        await db.SaveChangesAsync(ct);
        return ToDto(procedure);
    }

    public async Task<ProcedureDto> UpdateAsync(Guid id, ProcedureInputDto request, CancellationToken ct)
    {
        await permissions.RequireAsync(PermissionKeys.ProceduresEdit, ct);
        var procedure = await db.ClinicProcedures.FirstOrDefaultAsync(p => p.Id == id && p.ClinicId == scope.ClinicId, ct)
            ?? throw ApiException.NotFound();
        var before = ToDto(procedure);
        var (nameAr, nameEn, price) = Validate(request, creating: false);
        procedure.NameAr = nameAr ?? procedure.NameAr;
        procedure.NameEn = nameEn ?? procedure.NameEn;
        procedure.PriceEgp = price ?? procedure.PriceEgp;
        procedure.IsActive = request.IsActive ?? procedure.IsActive;
        procedure.SortOrder = request.SortOrder ?? procedure.SortOrder;
        procedure.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        db.ClinicAuditLog.Add(ClinicAudit.Record(procedure.ClinicId, current.Id, ClinicAudit.ProcedureEntity, procedure.Id, "updated", procedure.UpdatedAt, before, ToDto(procedure)));
        await db.SaveChangesAsync(ct);
        return ToDto(procedure);
    }

    private static (string? NameAr, string? NameEn, decimal? Price) Validate(ProcedureInputDto request, bool creating)
    {
        var errors = new ValidationErrors();
        errors.RequireText(request.NameAr, "nameAr", ClinicProcedure.MaxNameLength, required: creating);
        errors.RequireText(request.NameEn, "nameEn", ClinicProcedure.MaxNameLength, required: creating);
        if (request.PriceEgp is { } price)
        {
            errors.Require(price >= 0 && price <= ClinicProcedure.MaxPriceEgp, "priceEgp", "The price must be between 0 and 1,000,000 EGP.");
        }
        else if (creating)
        {
            errors.Require(false, "priceEgp", "The price is required.");
        }

        errors.ThrowIfAny();
        return (request.NameAr?.Trim(), request.NameEn?.Trim(), request.PriceEgp);
    }

    private static ProcedureDto ToDto(ClinicProcedure p) =>
        new(p.Id, p.NameAr, p.NameEn, p.PriceEgp, p.IsActive, p.SortOrder);
}

[ApiController]
[Route("api/v1/dashboard")]
[Authorize(Roles = Roles.Dashboard)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class DashboardProceduresController(ProcedureService procedures) : ControllerBase
{
    /// <summary>The clinic's price list, in the order the clinic reads it: every treatment, active or not. Needs <c>procedures.view</c>.</summary>
    [HttpGet("procedures")]
    [RequirePermission(PermissionKeys.ProceduresView)]
    [ProducesResponseType(typeof(List<ProcedureDto>), StatusCodes.Status200OK)]
    public Task<List<ProcedureDto>> List(CancellationToken ct) => procedures.ListAsync(ct);

    /// <summary>Add a treatment and its price. Needs <c>procedures.edit</c>: the owner holds it, a doctor and reception do not until he grants it.</summary>
    [HttpPost("procedures")]
    [RequirePermission(PermissionKeys.ProceduresEdit)]
    [ProducesResponseType(typeof(ProcedureDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Create(ProcedureInputDto request, CancellationToken ct)
    {
        var created = await procedures.CreateAsync(request, ct);
        return Created($"/api/v1/dashboard/procedures/{created.Id}", created);
    }

    /// <summary>Change a treatment's names, price or order, or take it off the list. Needs <c>procedures.edit</c>.</summary>
    [HttpPut("procedures/{id:guid}")]
    [RequirePermission(PermissionKeys.ProceduresEdit)]
    [ProducesResponseType(typeof(ProcedureDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<ProcedureDto> Update(Guid id, ProcedureInputDto request, CancellationToken ct) => procedures.UpdateAsync(id, request, ct);
}
