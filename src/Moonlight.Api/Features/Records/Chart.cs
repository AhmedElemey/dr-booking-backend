using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Records;

public sealed record ToothEntryDto(
    Guid Id,
    Guid PatientUserId,
    Guid? FamilyMemberId,
    Guid? AppointmentId,
    Guid? DoctorId,
    Guid AuthorUserId,
    string? AuthorName,
    int Tooth,
    string? Surfaces,
    ToothCondition Condition,
    ToothEntryStatus Status,
    string? Note,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    Guid? ProcedureId,
    string? ProcedureName,
    decimal? PriceEgp);

public sealed record ToothEntryInputDto(
    Guid? FamilyMemberId,
    Guid? AppointmentId,
    int? Tooth,
    string? Surfaces,
    ToothCondition? Condition,
    ToothEntryStatus? Status,
    string? Note,
    Guid? ProcedureId = null);

public sealed record ChartDto(IReadOnlyList<ToothEntryDto> Entries);

/// <summary>The dental chart of a patient: findings and treatments per tooth (FDI numbering), newest first.</summary>
public sealed class ChartService(MoonlightDbContext db, CurrentUser current, DashboardScope scope, Language lang, TimeProvider clock)
{
    private const string SurfaceLetters = "MODBLI";

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    // FDI: permanent teeth 11-18, 21-28, 31-38, 41-48; primary teeth 51-55, 61-65, 71-75, 81-85.
    public static bool IsValidTooth(int tooth)
    {
        var quadrant = tooth / 10;
        var position = tooth % 10;
        return quadrant switch
        {
            >= 1 and <= 4 => position is >= 1 and <= 8,
            >= 5 and <= 8 => position is >= 1 and <= 5,
            _ => false,
        };
    }

    public async Task<ChartDto> GetAsync(Guid userId, Guid? familyMemberId, CancellationToken ct)
    {
        await RequirePatientAsync(userId, familyMemberId, ct);
        var clinicId = scope.ClinicId;
        var entries = await db.ToothEntries.AsNoTracking()
            .Where(t => t.ClinicId == clinicId && t.PatientUserId == userId && t.FamilyMemberId == familyMemberId)
            .OrderByDescending(t => t.CreatedAt).ThenBy(t => t.Id).ToListAsync(ct);
        var chart = new ChartDto(await ToDtosAsync(entries, ct));
        LogAccess(MedicalRecordResource.Chart, userId, MedicalRecordAction.Viewed, userId, familyMemberId);
        await db.SaveChangesAsync(ct);
        return chart;
    }

    public async Task<ToothEntryDto> CreateAsync(Guid userId, ToothEntryInputDto request, CancellationToken ct)
    {
        var surfaces = Validate(request);
        await RequirePatientAsync(userId, request.FamilyMemberId, ct);

        Guid? doctorId = scope.IsDoctor ? current.DoctorId : null;
        if (request.AppointmentId is { } appointmentId)
        {
            var appointment = await scope.Appointments().AsNoTracking()
                .Where(a => a.Id == appointmentId && a.PatientUserId == userId)
                .Select(a => new { a.Slot!.DoctorId }).FirstOrDefaultAsync(ct)
                ?? throw ApiException.Validation("appointmentId", "This appointment is not one of yours.");
            doctorId ??= appointment.DoctorId;
        }

        var procedure = await ResolveProcedureAsync(request.ProcedureId, ct);
        var now = Now;
        var entry = new ToothEntry
        {
            ProcedureId = procedure?.Id,
            PriceEgp = procedure?.PriceEgp,
            PatientUserId = userId,
            FamilyMemberId = request.FamilyMemberId,
            AppointmentId = request.AppointmentId,
            DoctorId = doctorId,
            ClinicId = scope.ClinicId,
            AuthorUserId = current.Id,
            Tooth = request.Tooth!.Value,
            Surfaces = surfaces,
            Condition = request.Condition!.Value,
            Status = request.Status ?? ToothEntryStatus.Planned,
            Note = Clean(request.Note),
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.ToothEntries.Add(entry);
        LogAccess(MedicalRecordResource.Chart, entry.Id, MedicalRecordAction.Created, userId, request.FamilyMemberId);
        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([entry], ct))[0];
    }

    public async Task<ToothEntryDto> UpdateAsync(Guid id, ToothEntryInputDto request, CancellationToken ct)
    {
        var surfaces = Validate(request);
        var entry = await LoadEditableAsync(id, ct);
        // A new line brings its own price; the same line keeps the price the entry was written with, and clearing it
        // clears both, so an old entry never silently takes today's price.
        if (request.ProcedureId != entry.ProcedureId)
        {
            var procedure = await ResolveProcedureAsync(request.ProcedureId, ct);
            entry.ProcedureId = procedure?.Id;
            entry.PriceEgp = procedure?.PriceEgp;
        }

        entry.Tooth = request.Tooth!.Value;
        entry.Surfaces = surfaces;
        entry.Condition = request.Condition!.Value;
        entry.Status = request.Status ?? entry.Status;
        entry.Note = Clean(request.Note);
        entry.UpdatedAt = Now;
        LogAccess(MedicalRecordResource.Chart, entry.Id, MedicalRecordAction.Updated, entry.PatientUserId, entry.FamilyMemberId);
        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([entry], ct))[0];
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        var entry = await LoadEditableAsync(id, ct);
        LogAccess(MedicalRecordResource.Chart, entry.Id, MedicalRecordAction.Deleted, entry.PatientUserId, entry.FamilyMemberId);
        db.ToothEntries.Remove(entry);
        await db.SaveChangesAsync(ct);
    }

    // Writing the chart is the doctor's work: chart.edit is a doctor-only permission (Ahmed, Dec 21, 2026), so a caller
    // who reaches this point is a doctor and the only question left is whose entry it is. Another doctor reads it only.
    private async Task<ToothEntry> LoadEditableAsync(Guid id, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        var entry = await db.ToothEntries.FirstOrDefaultAsync(t => t.Id == id && t.ClinicId == clinicId, ct) ?? throw ApiException.NotFound();
        if (!await scope.Appointments().AnyAsync(a => a.PatientUserId == entry.PatientUserId, ct))
        {
            throw ApiException.NotFound();
        }

        if (entry.AuthorUserId != current.Id)
        {
            throw new ApiException(ErrorCodes.Forbidden);
        }

        return entry;
    }

    private async Task RequirePatientAsync(Guid userId, Guid? familyMemberId, CancellationToken ct)
    {
        if (!await scope.Appointments().AnyAsync(a => a.PatientUserId == userId, ct))
        {
            throw ApiException.NotFound();
        }

        if (familyMemberId is { } member && !await db.FamilyMembers.AnyAsync(f => f.Id == member && f.OwnerUserId == userId, ct))
        {
            throw ApiException.Validation("familyMemberId", "The family member does not belong to this patient.");
        }
    }

    // Returns the surfaces normalised to the canonical order (e.g. "DOM" becomes "MOD"), or null for the whole tooth.
    private static string? Validate(ToothEntryInputDto request)
    {
        var errors = new ValidationErrors()
            .Require(request.Tooth is { } t && IsValidTooth(t), "tooth", "tooth must be an FDI number: 11-18, 21-28, 31-38, 41-48 or 51-55, 61-65, 71-75, 81-85.")
            .Require(request.Condition is not null, "condition", "condition is required.")
            .RequireText(request.Note, "note", 1000, required: false);
        string? surfaces = null;
        if (!string.IsNullOrWhiteSpace(request.Surfaces))
        {
            var letters = request.Surfaces.Trim().ToUpperInvariant();
            var valid = letters.All(c => SurfaceLetters.Contains(c)) && letters.Distinct().Count() == letters.Length;
            errors.Require(valid, "surfaces", "surfaces may only contain M, O, D, B, L and I, each once.");
            if (valid)
            {
                surfaces = new string(SurfaceLetters.Where(letters.Contains).ToArray());
            }
        }

        errors.ThrowIfAny();
        return surfaces;
    }

    // The price list line the desk picked, from this clinic's own list. A line from another clinic is not one of ours.
    private async Task<ClinicProcedure?> ResolveProcedureAsync(Guid? procedureId, CancellationToken ct)
    {
        if (procedureId is not { } id)
        {
            return null;
        }

        var clinicId = scope.ClinicId;
        var procedure = await db.ClinicProcedures.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == id && p.ClinicId == clinicId, ct)
            ?? throw ApiException.Validation("procedureId", "This treatment is not on the clinic's price list.");

        // A treatment the clinic switched off its price list cannot be recorded on a new tooth, the same rule the
        // treatment plan follows (Ahmed, Dec 19, 2026). Rows already on a chart are read as they are: this only refuses
        // the new choice, never the old record.
        if (!procedure.IsActive)
        {
            throw ApiException.Validation("procedureId", "This treatment is no longer on the clinic's price list.");
        }

        return procedure;
    }

    private async Task<List<ToothEntryDto>> ToDtosAsync(IReadOnlyCollection<ToothEntry> entries, CancellationToken ct)
    {
        var authorIds = entries.Select(e => e.AuthorUserId).Distinct().ToList();
        var authors = await db.Users.AsNoTracking().Where(u => authorIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        var procedureIds = entries.Where(e => e.ProcedureId is not null).Select(e => e.ProcedureId!.Value).Distinct().ToList();
        var procedures = await db.ClinicProcedures.AsNoTracking()
            .Where(p => procedureIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, p => p, ct);
        return entries.Select(e =>
        {
            var procedure = e.ProcedureId is { } pid ? procedures.GetValueOrDefault(pid) : null;
            return new ToothEntryDto(
                e.Id, e.PatientUserId, e.FamilyMemberId, e.AppointmentId, e.DoctorId, e.AuthorUserId, authors.GetValueOrDefault(e.AuthorUserId),
                e.Tooth, e.Surfaces, e.Condition, e.Status, e.Note, e.CreatedAt, e.UpdatedAt,
                e.ProcedureId, procedure is null ? null : lang.Pick(procedure.NameAr, procedure.NameEn), e.PriceEgp);
        }).ToList();
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // The chart is part of the patient's medical record, so reading or changing it is logged like the rest.
    private void LogAccess(MedicalRecordResource resource, Guid resourceId, MedicalRecordAction action, Guid patientUserId, Guid? familyMemberId) =>
        db.MedicalRecordAccesses.Add(new MedicalRecordAccess
        {
            ClinicId = scope.ClinicId,
            PatientUserId = patientUserId,
            FamilyMemberId = familyMemberId,
            Resource = resource,
            ResourceId = resourceId,
            ActorUserId = current.Id,
            Action = action,
            CreatedAt = Now,
        });
}

[ApiController]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.PatientRecords)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class DashboardChartController(ChartService chart) : ControllerBase
{
    /// <summary>The patient's dental chart (or the family member's, with <c>familyMemberId</c>): every tooth entry, newest first.</summary>
    [HttpGet("api/v1/dashboard/patients/{userId:guid}/chart")]
    [RequireFeature(FeatureKeys.DentalChart)]
    [RequirePermission(PermissionKeys.ChartView)]
    [ProducesResponseType(typeof(ChartDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<ChartDto> Get(Guid userId, Guid? familyMemberId, CancellationToken ct) => chart.GetAsync(userId, familyMemberId, ct);

    /// <summary>Add a finding or treatment to a tooth (FDI number, optional surfaces M/O/D/B/L/I).</summary>
    [HttpPost("api/v1/dashboard/patients/{userId:guid}/chart")]
    [RequireFeature(FeatureKeys.DentalChart)]
    [RequirePermission(PermissionKeys.ChartEdit)]
    [ProducesResponseType(typeof(ToothEntryDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Create(Guid userId, ToothEntryInputDto request, CancellationToken ct)
    {
        var created = await chart.CreateAsync(userId, request, ct);
        return Created($"/api/v1/dashboard/chart/{created.Id}", created);
    }

    /// <summary>Edit a tooth entry (its author: the chart is the doctor's to write).</summary>
    [HttpPut("api/v1/dashboard/chart/{id:guid}")]
    [RequireFeature(FeatureKeys.DentalChart)]
    [RequirePermission(PermissionKeys.ChartEdit)]
    [ProducesResponseType(typeof(ToothEntryDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<ToothEntryDto> Update(Guid id, ToothEntryInputDto request, CancellationToken ct) => chart.UpdateAsync(id, request, ct);

    /// <summary>Delete a tooth entry (its author: the chart is the doctor's to write).</summary>
    [HttpDelete("api/v1/dashboard/chart/{id:guid}")]
    [RequireFeature(FeatureKeys.DentalChart)]
    [RequirePermission(PermissionKeys.ChartEdit)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        await chart.DeleteAsync(id, ct);
        return NoContent();
    }
}
