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

public sealed record PrescriptionTemplateItemDto(
    string Drug,
    string? Dose,
    string? Frequency,
    string? Duration,
    string? Instructions);

public sealed record PrescriptionTemplateDto(
    Guid Id,
    string Name,
    IReadOnlyList<PrescriptionTemplateItemDto> Items,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed record PrescriptionTemplateItemInputDto(
    string? Drug,
    string? Dose,
    string? Frequency,
    string? Duration,
    string? Instructions);

/// <summary>
/// What a doctor saves a template with. <c>PatientUserId</c> and <c>AppointmentId</c> are here only to be refused: a
/// template is a reusable wording, never a record of care, so a body that ties it to a person is answered rather than
/// dropped without a word (Ahmed, Dec 22, 2026).
/// </summary>
public sealed record PrescriptionTemplateInputDto(
    string? Name,
    IReadOnlyList<PrescriptionTemplateItemInputDto>? Items,
    Guid? PatientUserId = null,
    Guid? AppointmentId = null);

/// <summary>
/// What one tap writes: the patient the prescription is for, the visit it belongs to when the doctor is closing one,
/// and whether the patient may see it. The template's id is in the path; nothing else about the template comes from
/// the caller.
/// </summary>
public sealed record ApplyPrescriptionTemplateInputDto(
    Guid? FamilyMemberId = null,
    Guid? AppointmentId = null,
    bool? VisibleToPatient = null);

/// <summary>A template resolved into the text of a prescription: the name it is filed under and the body.</summary>
public sealed record PrescriptionTemplateTextDto(string Name, string Body);

/// <summary>
/// A doctor's own prescription templates: named lists of drug lines he adds to a prescription in one tap. Every row is
/// (clinic, doctor), so a doctor working in two clinics keeps a list in each and no one else in the clinic can read or
/// change his. Nothing here touches a patient: the template is text, and the prescription itself is written through the
/// existing record endpoint, with its consent, access log and audit.
/// </summary>
public sealed class PrescriptionTemplateService(MoonlightDbContext db, CurrentUser current, DashboardScope scope, TimeProvider clock)
{
    /// <summary>How many drug lines one template may hold.</summary>
    public const int MaxItems = 30;

    /// <summary>How many templates one doctor may keep in one clinic.</summary>
    public const int MaxTemplatesPerClinic = 50;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<List<PrescriptionTemplateDto>> ListAsync(CancellationToken ct)
    {
        var (clinicId, doctorId) = await OwnAsync(ct);
        var templates = await db.PrescriptionTemplates.AsNoTracking()
            .Where(t => t.ClinicId == clinicId && t.DoctorId == doctorId)
            .Include(t => t.Items)
            .OrderBy(t => t.Name).ThenBy(t => t.Id)
            .ToListAsync(ct);
        return templates.Select(t => ToDto(t, t.Items)).ToList();
    }

    public async Task<PrescriptionTemplateDto> CreateAsync(PrescriptionTemplateInputDto request, CancellationToken ct)
    {
        var (clinicId, doctorId) = await OwnAsync(ct);
        var (name, lines) = Validate(request);
        var kept = await db.PrescriptionTemplates.CountAsync(t => t.ClinicId == clinicId && t.DoctorId == doctorId, ct);
        if (kept >= MaxTemplatesPerClinic)
        {
            throw ApiException.Validation("templates", $"A doctor keeps at most {MaxTemplatesPerClinic} templates in one clinic.");
        }

        await RequireNameFreeAsync(clinicId, doctorId, name, null, ct);

        var now = Now;
        var template = new PrescriptionTemplate
        {
            ClinicId = clinicId,
            DoctorId = doctorId,
            Name = name,
            CreatedBy = current.Id,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var items = lines.Select((line, index) => ToEntity(line, index, template.Id)).ToList();
        db.PrescriptionTemplates.Add(template);
        db.PrescriptionTemplateItems.AddRange(items);
        await SaveAsync(ct);
        return ToDto(template, items);
    }

    public async Task<PrescriptionTemplateDto> UpdateAsync(Guid id, PrescriptionTemplateInputDto request, CancellationToken ct)
    {
        var (clinicId, doctorId) = await OwnAsync(ct);
        var template = await db.PrescriptionTemplates
            .Include(t => t.Items)
            .FirstOrDefaultAsync(t => t.Id == id && t.ClinicId == clinicId && t.DoctorId == doctorId, ct)
            ?? throw ApiException.NotFound();

        var (name, lines) = Validate(request);
        await RequireNameFreeAsync(clinicId, doctorId, name, template.Id, ct);

        template.Name = name;
        template.UpdatedAt = Now;
        // The lines are replaced as a set: a template is edited whole, so what the doctor sees is what he sent.
        db.PrescriptionTemplateItems.RemoveRange(template.Items);
        var items = lines.Select((line, index) => ToEntity(line, index, template.Id)).ToList();
        db.PrescriptionTemplateItems.AddRange(items);
        await SaveAsync(ct);
        return ToDto(template, items);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        var (clinicId, doctorId) = await OwnAsync(ct);
        var template = await db.PrescriptionTemplates
            .FirstOrDefaultAsync(t => t.Id == id && t.ClinicId == clinicId && t.DoctorId == doctorId, ct)
            ?? throw ApiException.NotFound();
        db.PrescriptionTemplates.Remove(template);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// One of his own templates as the text of a prescription. A template of another doctor, or of the same person in
    /// another clinic, is not found rather than refused: it does not exist for this caller.
    /// </summary>
    public async Task<PrescriptionTemplateTextDto> RenderAsync(Guid templateId, CancellationToken ct)
    {
        var (clinicId, doctorId) = await OwnAsync(ct);
        var template = await db.PrescriptionTemplates.AsNoTracking()
            .Include(t => t.Items)
            .FirstOrDefaultAsync(t => t.Id == templateId && t.ClinicId == clinicId && t.DoctorId == doctorId, ct)
            ?? throw ApiException.NotFound();
        return new PrescriptionTemplateTextDto(template.Name, PrescriptionTemplateRenderer.Render(template.Items));
    }

    // The clinic of the session and the doctor's own row in it. Only a doctor holds records.write, and the row has to
    // belong to this clinic: a session that carried another clinic's doctor id manages nothing here (Claude's review of
    // F3.1, Dec 22, 2026).
    private async Task<(Guid ClinicId, Guid DoctorId)> OwnAsync(CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        if (current.DoctorId is not { } doctorId
            || !await db.Doctors.AsNoTracking().AnyAsync(d => d.Id == doctorId && d.ClinicId == clinicId, ct))
        {
            throw new ApiException(ErrorCodes.Forbidden);
        }

        return (clinicId, doctorId);
    }

    // Two saves with one name at the same moment: the unique index is the rule that holds, so the doctor gets the same
    // answer the check above gives him instead of a server error.
    private async Task SaveAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException exception) when (IsDuplicateName(exception))
        {
            throw ApiException.Validation("name", "A template with this name already exists.");
        }
    }

    private static bool IsDuplicateName(DbUpdateException exception) =>
        exception.InnerException is Npgsql.PostgresException { SqlState: "23505" } postgres
        && postgres.ConstraintName == "ux_prescription_templates_clinic_doctor_name";

    // The table keeps one name per (clinic, doctor) with a unique index; this answers the doctor in words instead of
    // letting the index come back as a server error.
    private async Task RequireNameFreeAsync(Guid clinicId, Guid doctorId, string name, Guid? exceptId, CancellationToken ct)
    {
        var query = db.PrescriptionTemplates.AsNoTracking()
            .Where(t => t.ClinicId == clinicId && t.DoctorId == doctorId && t.Name == name);
        if (exceptId is { } id)
        {
            query = query.Where(t => t.Id != id);
        }

        if (await query.AnyAsync(ct))
        {
            throw ApiException.Validation("name", "A template with this name already exists.");
        }
    }

    private static (string Name, List<PrescriptionTemplateItemInputDto> Lines) Validate(PrescriptionTemplateInputDto request)
    {
        var errors = new ValidationErrors();
        // A template is a wording, not a record of care: a body that ties it to a person is refused, never stored.
        errors.Require(request.PatientUserId is null && request.AppointmentId is null, "template",
            "A prescription template holds no patient and no appointment.");
        errors.RequireText(request.Name, "name", 200);

        var lines = request.Items?.ToList() ?? [];
        if (lines.Count == 0)
        {
            errors.Add("items", "A template needs at least one drug line.");
        }

        if (lines.Count > MaxItems)
        {
            errors.Add("items", $"A template holds at most {MaxItems} drug lines.");
        }

        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            errors.RequireText(line.Drug, $"items[{index}].drug", 200);
            errors.RequireText(line.Dose, $"items[{index}].dose", 100, required: false);
            errors.RequireText(line.Frequency, $"items[{index}].frequency", 100, required: false);
            errors.RequireText(line.Duration, $"items[{index}].duration", 100, required: false);
            errors.RequireText(line.Instructions, $"items[{index}].instructions", 500, required: false);
        }

        errors.ThrowIfAny();
        return (request.Name!.Trim(), lines);
    }

    private static PrescriptionTemplateItem ToEntity(PrescriptionTemplateItemInputDto line, int sortOrder, Guid templateId) =>
        new()
        {
            TemplateId = templateId,
            SortOrder = sortOrder,
            Drug = line.Drug!.Trim(),
            Dose = Clean(line.Dose),
            Frequency = Clean(line.Frequency),
            Duration = Clean(line.Duration),
            Instructions = Clean(line.Instructions),
        };

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static PrescriptionTemplateDto ToDto(PrescriptionTemplate template, IEnumerable<PrescriptionTemplateItem> items) =>
        new(template.Id, template.Name,
            items.OrderBy(i => i.SortOrder).Select(i => new PrescriptionTemplateItemDto(i.Drug, i.Dose, i.Frequency, i.Duration, i.Instructions)).ToList(),
            template.CreatedAt, template.UpdatedAt);
}

[ApiController]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.PrescriptionTemplates)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class DashboardPrescriptionTemplatesController(PrescriptionTemplateService templates, RecordsService records) : ControllerBase
{
    /// <summary>The doctor's own templates in this clinic, by name.</summary>
    [HttpGet("api/v1/dashboard/prescription-templates")]
    [RequirePermission(PermissionKeys.RecordsWrite)]
    [ProducesResponseType(typeof(List<PrescriptionTemplateDto>), StatusCodes.Status200OK)]
    public Task<List<PrescriptionTemplateDto>> List(CancellationToken ct) => templates.ListAsync(ct);

    /// <summary>Save a new template: a name and up to 30 drug lines. No patient, no appointment.</summary>
    [HttpPost("api/v1/dashboard/prescription-templates")]
    [RequirePermission(PermissionKeys.RecordsWrite)]
    [ProducesResponseType(typeof(PrescriptionTemplateDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Create(PrescriptionTemplateInputDto request, CancellationToken ct)
    {
        var created = await templates.CreateAsync(request, ct);
        return Created($"/api/v1/dashboard/prescription-templates/{created.Id}", created);
    }

    /// <summary>Edit one of his own templates: the name and the whole set of drug lines.</summary>
    [HttpPut("api/v1/dashboard/prescription-templates/{id:guid}")]
    [RequirePermission(PermissionKeys.RecordsWrite)]
    [ProducesResponseType(typeof(PrescriptionTemplateDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<PrescriptionTemplateDto> Update(Guid id, PrescriptionTemplateInputDto request, CancellationToken ct) =>
        templates.UpdateAsync(id, request, ct);

    /// <summary>
    /// Write one prescription from one of his own templates: the template's lines become the body of a single
    /// <c>Prescription</c> entry, filed through the same record path as a hand-written one, with its access log and
    /// audit. The template itself never touches the patient.
    /// </summary>
    [HttpPost("api/v1/dashboard/patients/{userId:guid}/prescription-templates/{templateId:guid}")]
    [RequirePermission(PermissionKeys.RecordsWrite)]
    [ProducesResponseType(typeof(RecordDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Apply(Guid userId, Guid templateId, ApplyPrescriptionTemplateInputDto request, CancellationToken ct)
    {
        var text = await templates.RenderAsync(templateId, ct);
        var entry = await records.CreateRecordAsync(
            userId,
            new RecordInputDto(request.FamilyMemberId, request.AppointmentId, RecordKind.Prescription, text.Name, text.Body, request.VisibleToPatient ?? true),
            ct);
        return Created($"/api/v1/dashboard/patients/{userId}/records/{entry.Id}", entry);
    }

    /// <summary>Delete one of his own templates.</summary>
    [HttpDelete("api/v1/dashboard/prescription-templates/{id:guid}")]
    [RequirePermission(PermissionKeys.RecordsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        await templates.DeleteAsync(id, ct);
        return NoContent();
    }
}
