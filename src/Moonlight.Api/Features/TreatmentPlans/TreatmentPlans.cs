using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Auth;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Records;
using Moonlight.Api.Features.Team;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.TreatmentPlans;

public sealed record PlanItemDto(
    Guid Id,
    Guid StageId,
    Guid ProcedureId,
    string NameAr,
    string NameEn,
    decimal PriceEgp,
    int Quantity,
    decimal LineTotalEgp,
    int? Tooth,
    string? Surfaces,
    string? Note);

public sealed record PlanStageDto(
    Guid Id,
    string Title,
    string? Note,
    int SortOrder,
    decimal SubtotalEgp,
    IReadOnlyList<PlanItemDto> Items);

public sealed record PlanDto(
    Guid Id,
    Guid PatientUserId,
    Guid? FamilyMemberId,
    Guid? DoctorId,
    string? DoctorName,
    string Title,
    string? Note,
    TreatmentPlanStatus Status,
    decimal TotalEgp,
    IReadOnlyList<PlanStageDto> Stages,
    Guid CreatedByUserId,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    // TotalEgp is what the patient owes: the lines minus the admin's discount. These say what the lines came to and what
    // came off, so a screen can show both without doing the arithmetic.
    decimal GrossTotalEgp = 0m,
    decimal DiscountEgp = 0m,
    decimal? DiscountPercent = null,
    string? DiscountReason = null,
    DateTime? DiscountAt = null);

/// <summary>One plan as the payments screen reads it: what it totals, and nothing of its stages.</summary>
public sealed record PlanSummaryDto(
    Guid Id,
    string Title,
    TreatmentPlanStatus Status,
    decimal TotalEgp,
    int StageCount,
    int ItemCount,
    DateTime CreatedAt,
    decimal DiscountEgp = 0m);

public sealed record PlanItemInputDto(Guid? ProcedureId, int? Quantity, int? Tooth, string? Surfaces, string? Note);

public sealed record PlanStageInputDto(string? Title, string? Note, int? SortOrder, IReadOnlyList<PlanItemInputDto>? Items);

public sealed record PlanInputDto(
    string? Title,
    string? Note,
    Guid? FamilyMemberId,
    Guid? DoctorId,
    IReadOnlyList<PlanStageInputDto>? Stages);

/// <summary>A plan's own fields: what it is called, what it is for, and where it stands.</summary>
public sealed record PlanUpdateDto(string? Title, string? Note, TreatmentPlanStatus? Status);

/// <summary>
/// A patient's dental treatment plan: the work in the order it will be done, stage by stage, each line priced from the
/// clinic's own price list. The doctor who writes a plan (or the clinic admin, or the desk) changes it; another doctor
/// reads it. Reading or changing a plan is part of the medical record, so it is written down like the chart is.
/// </summary>
public sealed class TreatmentPlanService(MoonlightDbContext db, CurrentUser current, DashboardScope scope, Language lang, TimeProvider clock)
{
    private const string SurfaceLetters = "MODBLI";
    private const string PlanEntity = "treatmentPlan";

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<List<PlanSummaryDto>> ListAsync(Guid userId, Guid? familyMemberId, CancellationToken ct)
    {
        await RequirePatientAsync(userId, familyMemberId, ct);
        var clinicId = scope.ClinicId;
        var plans = await db.TreatmentPlans.AsNoTracking()
            .Where(p => p.ClinicId == clinicId && p.PatientUserId == userId && p.FamilyMemberId == familyMemberId)
            .OrderByDescending(p => p.CreatedAt).ThenBy(p => p.Id)
            .Select(p => new PlanSummaryDto(
                p.Id,
                p.Title,
                p.Status,
                (p.Stages.SelectMany(s => s.Items).Sum(i => (decimal?)(i.PriceEgp * i.Quantity)) ?? 0m) - p.DiscountEgp,
                p.Stages.Count,
                p.Stages.SelectMany(s => s.Items).Count(),
                p.CreatedAt,
                p.DiscountEgp))
            .ToListAsync(ct);
        LogAccess(MedicalRecordResource.TreatmentPlan, userId, MedicalRecordAction.Viewed, userId, familyMemberId);
        await db.SaveChangesAsync(ct);
        return plans;
    }

    public async Task<PlanDto> GetAsync(Guid id, CancellationToken ct)
    {
        var plan = await LoadAsync(id, ct);
        LogAccess(MedicalRecordResource.TreatmentPlan, id, MedicalRecordAction.Viewed, plan.PatientUserId, plan.FamilyMemberId);
        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([plan], ct))[0];
    }

    public async Task<PlanDto> CreateAsync(Guid userId, PlanInputDto request, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        // Writing a plan is the doctor's work; the clinic admin writes one too. The desk reads plans and records the
        // money against them, and never writes one (Ahmed, Dec 19, 2026).
        await RequirePlannerAsync(ct);
        await RequirePatientAsync(userId, request.FamilyMemberId, ct);
        var title = ValidatePlan(request);
        var doctorId = await ResolveDoctorAsync(request.DoctorId, ct);
        var now = Now;
        var plan = new TreatmentPlan
        {
            ClinicId = clinicId,
            PatientUserId = userId,
            FamilyMemberId = request.FamilyMemberId,
            DoctorId = doctorId,
            Title = title!,
            Note = Clean(request.Note),
            Status = TreatmentPlanStatus.Draft,
            CreatedByUserId = current.Id,
            CreatedAt = now,
            UpdatedAt = now,
        };

        // The stages and their lines come with the plan when the dashboard writes it in one go; a plan with no stage yet
        // is allowed, so the doctor can save the heading and keep going.
        var stages = request.Stages ?? [];
        var procedures = await ProceduresForAsync(stages, ct);
        for (var index = 0; index < stages.Count; index++)
        {
            var stageInput = stages[index];
            var stage = new TreatmentPlanStage
            {
                ClinicId = clinicId,
                PlanId = plan.Id,
                Title = ValidateStageTitle(stageInput, index)!,
                Note = Clean(stageInput.Note),
                SortOrder = stageInput.SortOrder ?? index,
                CreatedAt = now,
                UpdatedAt = now,
            };
            AddItems(stage, stageInput.Items, procedures, now);
            plan.Stages.Add(stage);
        }

        db.TreatmentPlans.Add(plan);
        db.ClinicAuditLog.Add(ClinicAudit.Record(clinicId, current.Id, PlanEntity, plan.Id, "created", now, after: SummaryOf(plan)));
        LogAccess(MedicalRecordResource.TreatmentPlan, plan.Id, MedicalRecordAction.Created, userId, plan.FamilyMemberId);
        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([plan], ct))[0];
    }

    public async Task<PlanDto> UpdateAsync(Guid id, PlanUpdateDto request, CancellationToken ct)
    {
        var plan = await LoadEditableAsync(id, ct);
        var before = SummaryOf(plan);
        var errors = new ValidationErrors().RequireText(request.Title, "title", TreatmentPlan.MaxTitleLength, required: false)
            .RequireText(request.Note, "note", TreatmentPlan.MaxNoteLength, required: false);
        errors.ThrowIfAny();
        if (request.Title is not null)
        {
            plan.Title = request.Title.Trim();
        }

        if (request.Note is not null)
        {
            plan.Note = Clean(request.Note);
        }

        if (request.Status is { } status && status != plan.Status)
        {
            RequireTransition(plan.Status, status);
            plan.Status = status;
        }

        plan.UpdatedAt = Now;
        db.ClinicAuditLog.Add(ClinicAudit.Record(plan.ClinicId, current.Id, PlanEntity, plan.Id, "updated", plan.UpdatedAt, before, SummaryOf(plan)));
        LogAccess(MedicalRecordResource.TreatmentPlan, plan.Id, MedicalRecordAction.Updated, plan.PatientUserId, plan.FamilyMemberId);
        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([plan], ct))[0];
    }

    /// <summary>Only a draft that was never worked from can be thrown away: anything further along is cancelled instead.</summary>
    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        // The check and the delete share one transaction holding the plan row, the same lock the money paths take when
        // they record or cancel a payment (PlanInstallmentService.LockPlanAsync), so a payment cannot land between the
        // check and the delete.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockPlanAsync(id, ct);
        var plan = await LoadEditableAsync(id, ct);
        if (plan.Status != TreatmentPlanStatus.Draft)
        {
            throw ApiException.Unprocessable("status",
                "Only a draft plan can be deleted. Cancel the plan instead.",
                "لا يمكن حذف إلا الخطة المسودة. ألغِ الخطة بدلًا من حذفها.");
        }

        // Any payment row on the plan, whatever its state: a cancelled payment is still a row the clinic keeps, and the
        // plan cascade would delete it along with the installments (Ahmed, Dec 22, 2026).
        if (await db.TreatmentPlanPayments.AnyAsync(p => p.PlanId == id, ct))
        {
            throw new ApiException(ErrorCodes.PlanHasPayments);
        }
        // The same for money a desk payment allocated to one of the plan's installments: the plan cascade would take the
        // allocation with the installment (Ahmed, Dec 22, 2026).
        if (await db.PaymentAllocations.AnyAsync(a => a.Installment!.PlanId == id, ct))
        {
            throw new ApiException(ErrorCodes.PlanHasAllocations);
        }

        db.TreatmentPlans.Remove(plan);
        db.ClinicAuditLog.Add(ClinicAudit.Record(plan.ClinicId, current.Id, PlanEntity, plan.Id, "deleted", Now, SummaryOf(plan)));
        LogAccess(MedicalRecordResource.TreatmentPlan, plan.Id, MedicalRecordAction.Deleted, plan.PatientUserId, plan.FamilyMemberId);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsForeignKeyViolation(DbErrors.AllocationInstallmentConstraint))
        {
            // A payment allocated to one of the plan's installments landed between the check and the delete: the cascade
            // reaches the installment and the database refuses it. The caller gets the same 409, not a 500 (Claude, on #282).
            throw new ApiException(ErrorCodes.PlanHasAllocations);
        }

        await tx.CommitAsync(ct);
    }

    // The same row lock the money paths take before they read what is left of an installment.
    private Task LockPlanAsync(Guid planId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM treatment_plans WHERE id = {planId} FOR UPDATE", ct);

    public async Task<PlanDto> AddStageAsync(Guid planId, PlanStageInputDto request, CancellationToken ct)
    {
        var plan = await LoadEditableAsync(planId, ct);
        RequireNoDiscount(plan);
        var now = Now;
        var stage = new TreatmentPlanStage
        {
            ClinicId = plan.ClinicId,
            PlanId = plan.Id,
            Title = ValidateStageTitle(request, plan.Stages.Count)!,
            Note = Clean(request.Note),
            SortOrder = request.SortOrder ?? plan.Stages.Count,
            CreatedAt = now,
            UpdatedAt = now,
        };
        AddItems(stage, request.Items, await ProceduresForAsync([request], ct), now);
        plan.Stages.Add(stage);
        // A row added to a loaded graph carries its own id already, so it is named as new here or EF would try to update
        // a row that was never inserted.
        db.TreatmentPlanStages.Add(stage);
        Touch(plan, now, "stageAdded", stage.Id);
        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([plan], ct))[0];
    }

    public async Task<PlanDto> UpdateStageAsync(Guid planId, Guid stageId, PlanStageInputDto request, CancellationToken ct)
    {
        var plan = await LoadEditableAsync(planId, ct);
        var stage = plan.Stages.FirstOrDefault(s => s.Id == stageId) ?? throw ApiException.NotFound();
        var errors = new ValidationErrors().RequireText(request.Title, "title", TreatmentPlanStage.MaxTitleLength, required: false)
            .RequireText(request.Note, "note", 2000, required: false)
            .Require(request.SortOrder is null or >= 0 and <= 10_000, "sortOrder", "sortOrder must be between 0 and 10,000.");
        errors.ThrowIfAny();
        if (request.Title is not null)
        {
            stage.Title = request.Title.Trim();
        }

        if (request.Note is not null)
        {
            stage.Note = Clean(request.Note);
        }

        if (request.SortOrder is { } order)
        {
            stage.SortOrder = order;
        }

        var now = Now;
        stage.UpdatedAt = now;
        Touch(plan, now, "stageUpdated", stage.Id);
        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([plan], ct))[0];
    }

    public async Task<PlanDto> DeleteStageAsync(Guid planId, Guid stageId, CancellationToken ct)
    {
        var plan = await LoadEditableAsync(planId, ct);
        var stage = plan.Stages.FirstOrDefault(s => s.Id == stageId) ?? throw ApiException.NotFound();
        RequireNoDiscount(plan);
        plan.Stages.Remove(stage);
        db.TreatmentPlanStages.Remove(stage);
        Touch(plan, Now, "stageDeleted", stage.Id);
        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([plan], ct))[0];
    }

    public async Task<PlanDto> AddItemAsync(Guid planId, Guid stageId, PlanItemInputDto request, CancellationToken ct)
    {
        var plan = await LoadEditableAsync(planId, ct);
        var stage = plan.Stages.FirstOrDefault(s => s.Id == stageId) ?? throw ApiException.NotFound();
        RequireNoDiscount(plan);
        var procedures = await ProceduresForAsync([new PlanStageInputDto(null, null, null, [request])], ct);
        var now = Now;
        foreach (var item in AddItems(stage, [request], procedures, now))
        {
            db.TreatmentPlanItems.Add(item);
        }

        stage.UpdatedAt = now;
        Touch(plan, now, "itemAdded", stage.Id);
        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([plan], ct))[0];
    }

    public async Task<PlanDto> UpdateItemAsync(Guid planId, Guid stageId, Guid itemId, PlanItemInputDto request, CancellationToken ct)
    {
        var plan = await LoadEditableAsync(planId, ct);
        var stage = plan.Stages.FirstOrDefault(s => s.Id == stageId) ?? throw ApiException.NotFound();
        var item = stage.Items.FirstOrDefault(i => i.Id == itemId) ?? throw ApiException.NotFound();
        RequireNoDiscount(plan);
        var (tooth, surfaces) = ValidatePlacement(request);
        var errors = new ValidationErrors()
            .Require(request.Quantity is null or >= 1 and <= TreatmentPlanItem.MaxQuantity, "quantity", "quantity must be between 1 and 50.")
            .RequireText(request.Note, "note", 1000, required: false);
        errors.ThrowIfAny();

        // A new treatment on the line brings its own price; the same treatment keeps the price the line was written
        // with, so editing a note never re-prices work that was already quoted.
        if (request.ProcedureId is { } procedureId && procedureId != item.ProcedureId)
        {
            var procedure = await ProcedureAsync(procedureId, ct);
            item.ProcedureId = procedure.Id;
            item.NameAr = procedure.NameAr;
            item.NameEn = procedure.NameEn;
            item.PriceEgp = procedure.PriceEgp;
        }

        item.Quantity = request.Quantity ?? item.Quantity;
        item.Tooth = tooth;
        item.Surfaces = surfaces;
        item.Note = Clean(request.Note);
        var now = Now;
        item.UpdatedAt = now;
        stage.UpdatedAt = now;
        Touch(plan, now, "itemUpdated", item.Id);
        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([plan], ct))[0];
    }

    public async Task<PlanDto> DeleteItemAsync(Guid planId, Guid stageId, Guid itemId, CancellationToken ct)
    {
        var plan = await LoadEditableAsync(planId, ct);
        var stage = plan.Stages.FirstOrDefault(s => s.Id == stageId) ?? throw ApiException.NotFound();
        var item = stage.Items.FirstOrDefault(i => i.Id == itemId) ?? throw ApiException.NotFound();
        RequireNoDiscount(plan);
        stage.Items.Remove(item);
        db.TreatmentPlanItems.Remove(item);
        var now = Now;
        stage.UpdatedAt = now;
        Touch(plan, now, "itemDeleted", item.Id);
        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([plan], ct))[0];
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    private List<TreatmentPlanItem> AddItems(TreatmentPlanStage stage, IReadOnlyList<PlanItemInputDto>? items, IReadOnlyDictionary<Guid, ClinicProcedure> procedures, DateTime now)
    {
        var created = new List<TreatmentPlanItem>();
        if (items is null)
        {
            return created;
        }

        foreach (var input in items)
        {
            var (tooth, surfaces) = ValidatePlacement(input);
            var errors = new ValidationErrors()
                .Require(input.ProcedureId is not null, "procedureId", "Each line needs a treatment from the clinic's price list.")
                .Require(input.Quantity is null or >= 1 and <= TreatmentPlanItem.MaxQuantity, "quantity", "quantity must be between 1 and 50.")
                .RequireText(input.Note, "note", 1000, required: false);
            errors.ThrowIfAny();
            if (input.ProcedureId is not { } procedureId)
            {
                continue;
            }

            if (!procedures.TryGetValue(procedureId, out var procedure))
            {
                throw ApiException.Validation("procedureId", "This treatment is not on the clinic's price list.");
            }

            var item = new TreatmentPlanItem
            {
                ClinicId = stage.ClinicId,
                PlanId = stage.PlanId,
                StageId = stage.Id,
                ProcedureId = procedure.Id,
                NameAr = procedure.NameAr,
                NameEn = procedure.NameEn,
                PriceEgp = procedure.PriceEgp,
                Quantity = input.Quantity ?? 1,
                Tooth = tooth,
                Surfaces = surfaces,
                Note = Clean(input.Note),
                CreatedAt = now,
                UpdatedAt = now,
            };
            stage.Items.Add(item);
            created.Add(item);
        }

        return created;
    }

    private async Task<Dictionary<Guid, ClinicProcedure>> ProceduresForAsync(IReadOnlyList<PlanStageInputDto> stages, CancellationToken ct)
    {
        var ids = stages.SelectMany(s => s.Items ?? []).Select(i => i.ProcedureId).Where(id => id is not null).Select(id => id!.Value).Distinct().ToList();
        return await ProceduresAsync(ids, ct);
    }

    private async Task<Dictionary<Guid, ClinicProcedure>> ProceduresAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var clinicId = scope.ClinicId;
        var rows = await db.ClinicProcedures.AsNoTracking()
            .Where(p => p.ClinicId == clinicId && ids.Contains(p.Id) && p.IsActive)
            .ToListAsync(ct);
        return rows.ToDictionary(p => p.Id);
    }

    private async Task<ClinicProcedure> ProcedureAsync(Guid id, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        var procedure = await db.ClinicProcedures.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id && p.ClinicId == clinicId, ct)
            ?? throw ApiException.Validation("procedureId", "This treatment is not on the clinic's price list.");
        if (!procedure.IsActive)
        {
            throw ApiException.Validation("procedureId", "This treatment is no longer on the clinic's price list.");
        }

        return procedure;
    }

    // A plan belongs to the doctor who wrote it: the clinic admin changes any plan, another doctor and the desk read it.
    private async Task<TreatmentPlan> LoadEditableAsync(Guid id, CancellationToken ct)
    {
        // The role is settled before the plan is looked up, so the desk is refused by role and another clinic stays a 404.
        await RequirePlannerAsync(ct);
        var plan = await LoadAsync(id, ct);
        if (await db.IsClinicAdminAsync(current.Id, plan.ClinicId, ct))
        {
            return plan;
        }

        if (!scope.IsDoctor || plan.CreatedByUserId != current.Id)
        {
            throw new ApiException(ErrorCodes.Forbidden);
        }

        return plan;
    }

    /// <summary>Only a doctor or the clinic admin writes a plan; the desk reads it and records the money against it.</summary>
    private async Task RequirePlannerAsync(CancellationToken ct)
    {
        if (scope.IsDoctor || await db.IsClinicAdminAsync(current.Id, scope.ClinicId, ct))
        {
            return;
        }

        throw new ApiException(ErrorCodes.Forbidden);
    }

    private async Task<TreatmentPlan> LoadAsync(Guid id, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        var plan = await db.TreatmentPlans
            .Include(p => p.Stages).ThenInclude(s => s.Items)
            .FirstOrDefaultAsync(p => p.Id == id && p.ClinicId == clinicId, ct) ?? throw ApiException.NotFound();
        await RequirePatientAsync(plan.PatientUserId, plan.FamilyMemberId, ct);
        return plan;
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

    // A doctor's plan is his own; the desk may name a doctor when it writes one.
    private async Task<Guid?> ResolveDoctorAsync(Guid? requested, CancellationToken ct)
    {
        var doctorId = scope.IsDoctor ? current.DoctorId : requested;
        if (doctorId is not { } id)
        {
            return null;
        }

        if (!await scope.Doctors().AnyAsync(d => d.Id == id, ct))
        {
            throw ApiException.Validation("doctorId", "This doctor is not part of the clinic.");
        }

        return id;
    }

    private static string? ValidatePlan(PlanInputDto request)
    {
        var errors = new ValidationErrors()
            .RequireText(request.Title, "title", TreatmentPlan.MaxTitleLength)
            .RequireText(request.Note, "note", TreatmentPlan.MaxNoteLength, required: false);
        errors.ThrowIfAny();
        return request.Title?.Trim();
    }

    private static string? ValidateStageTitle(PlanStageInputDto request, int index)
    {
        var errors = new ValidationErrors().RequireText(request.Title, $"stages[{index}].title", TreatmentPlanStage.MaxTitleLength);
        errors.ThrowIfAny();
        return request.Title?.Trim();
    }

    private static (int? Tooth, string? Surfaces) ValidatePlacement(PlanItemInputDto request)
    {
        var errors = new ValidationErrors()
            .Require(request.Tooth is null || ChartService.IsValidTooth(request.Tooth.Value), "tooth", "tooth must be an FDI number: 11-18, 21-28, 31-38, 41-48 or 51-55, 61-65, 71-75, 81-85.");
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
        return (request.Tooth, surfaces);
    }

    private static void RequireTransition(TreatmentPlanStatus from, TreatmentPlanStatus to)
    {
        var allowed = (from, to) switch
        {
            (TreatmentPlanStatus.Draft, TreatmentPlanStatus.Active) => true,
            (TreatmentPlanStatus.Draft, TreatmentPlanStatus.Cancelled) => true,
            (TreatmentPlanStatus.Active, TreatmentPlanStatus.Completed) => true,
            (TreatmentPlanStatus.Active, TreatmentPlanStatus.Cancelled) => true,
            _ => false,
        };
        if (!allowed)
        {
            throw new ApiException(ErrorCodes.InvalidTransition);
        }
    }

    private void Touch(TreatmentPlan plan, DateTime now, string action, Guid targetId)
    {
        plan.UpdatedAt = now;
        db.ClinicAuditLog.Add(ClinicAudit.Record(plan.ClinicId, current.Id, PlanEntity, plan.Id, action, now, after: new { id = targetId }));
    }

    private static decimal TotalOf(TreatmentPlan plan) => plan.NetTotalEgp();

    // The lines are a percentage of the quote the discount was given on, so they cannot move under it: the admin clears the
    // discount, changes the lines, and applies it again on the new total.
    private static void RequireNoDiscount(TreatmentPlan plan)
    {
        if (plan.DiscountEgp > 0)
        {
            throw new ApiException(ErrorCodes.PlanHasDiscount);
        }
    }

    private static object SummaryOf(TreatmentPlan plan) => new
    {
        id = plan.Id,
        patientUserId = plan.PatientUserId,
        familyMemberId = plan.FamilyMemberId,
        doctorId = plan.DoctorId,
        title = plan.Title,
        status = plan.Status.ToString(),
        totalEgp = TotalOf(plan),
        discountEgp = plan.DiscountEgp,
        stages = plan.Stages.Count,
        items = plan.Stages.Sum(s => s.Items.Count),
    };

    private async Task<List<PlanDto>> ToDtosAsync(IReadOnlyCollection<TreatmentPlan> plans, CancellationToken ct)
    {
        var doctorIds = plans.Select(p => p.DoctorId).Where(id => id is not null).Select(id => id!.Value).Distinct().ToList();
        var doctors = await db.Doctors.AsNoTracking().Where(d => doctorIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, ct);
        return plans.Select(p => new PlanDto(
            p.Id,
            p.PatientUserId,
            p.FamilyMemberId,
            p.DoctorId,
            p.DoctorId is { } id && doctors.TryGetValue(id, out var doctor) ? lang.Pick(doctor.NameAr, doctor.NameEn) : null,
            p.Title,
            p.Note,
            p.Status,
            TotalOf(p),
            p.Stages.OrderBy(s => s.SortOrder).ThenBy(s => s.Title).Select(s => new PlanStageDto(
                s.Id,
                s.Title,
                s.Note,
                s.SortOrder,
                Math.Round(s.Items.Sum(i => Math.Round(i.PriceEgp * i.Quantity, 2, MidpointRounding.AwayFromZero)), 2, MidpointRounding.AwayFromZero),
                s.Items.OrderBy(i => i.Tooth).ThenBy(i => i.NameAr).Select(i => new PlanItemDto(
                    i.Id, i.StageId, i.ProcedureId, i.NameAr, i.NameEn, i.PriceEgp, i.Quantity,
                    Math.Round(i.PriceEgp * i.Quantity, 2, MidpointRounding.AwayFromZero), i.Tooth, i.Surfaces, i.Note)).ToList())).ToList(),
            p.CreatedByUserId,
            p.CreatedAt,
            p.UpdatedAt,
            p.GrossTotalEgp(),
            p.DiscountEgp,
            p.DiscountPercent,
            p.DiscountReason,
            p.DiscountAt)).ToList();
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // A plan is part of the patient's medical record, so reading or changing it is logged like the rest.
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
[RequireFeature(FeatureKeys.DentalPlans)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class DashboardTreatmentPlansController(TreatmentPlanService plans) : ControllerBase
{
    /// <summary>A patient's plans (or a family member's, with <c>familyMemberId</c>): what each totals, newest first.</summary>
    [HttpGet("api/v1/dashboard/patients/{userId:guid}/treatment-plans")]
    [ProducesResponseType(typeof(List<PlanSummaryDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<List<PlanSummaryDto>> List(Guid userId, Guid? familyMemberId, CancellationToken ct) => plans.ListAsync(userId, familyMemberId, ct);

    /// <summary>Write a plan, with its stages and their lines, in one go.</summary>
    [HttpPost("api/v1/dashboard/patients/{userId:guid}/treatment-plans")]
    [ProducesResponseType(typeof(PlanDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Create(Guid userId, PlanInputDto request, CancellationToken ct)
    {
        var created = await plans.CreateAsync(userId, request, ct);
        return Created($"/api/v1/dashboard/treatment-plans/{created.Id}", created);
    }

    /// <summary>One plan, with its stages and lines.</summary>
    [HttpGet("api/v1/dashboard/treatment-plans/{id:guid}")]
    [ProducesResponseType(typeof(PlanDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<PlanDto> Get(Guid id, CancellationToken ct) => plans.GetAsync(id, ct);

    /// <summary>Change a plan's title, note or status.</summary>
    [HttpPut("api/v1/dashboard/treatment-plans/{id:guid}")]
    [ProducesResponseType(typeof(PlanDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<PlanDto> Update(Guid id, PlanUpdateDto request, CancellationToken ct) => plans.UpdateAsync(id, request, ct);

    /// <summary>Throw away a draft plan that was never worked from.</summary>
    [HttpDelete("api/v1/dashboard/treatment-plans/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        await plans.DeleteAsync(id, ct);
        return NoContent();
    }

    /// <summary>Add a stage to a plan.</summary>
    [HttpPost("api/v1/dashboard/treatment-plans/{id:guid}/stages")]
    [ProducesResponseType(typeof(PlanDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<PlanDto> AddStage(Guid id, PlanStageInputDto request, CancellationToken ct) => plans.AddStageAsync(id, request, ct);

    /// <summary>Rename a stage, change its note or move it in the order.</summary>
    [HttpPut("api/v1/dashboard/treatment-plans/{id:guid}/stages/{stageId:guid}")]
    [ProducesResponseType(typeof(PlanDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<PlanDto> UpdateStage(Guid id, Guid stageId, PlanStageInputDto request, CancellationToken ct) =>
        plans.UpdateStageAsync(id, stageId, request, ct);

    /// <summary>Remove a stage and the lines in it.</summary>
    [HttpDelete("api/v1/dashboard/treatment-plans/{id:guid}/stages/{stageId:guid}")]
    [ProducesResponseType(typeof(PlanDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<PlanDto> DeleteStage(Guid id, Guid stageId, CancellationToken ct) => plans.DeleteStageAsync(id, stageId, ct);

    /// <summary>Add a treatment to a stage: the price comes from the clinic's price list at this moment.</summary>
    [HttpPost("api/v1/dashboard/treatment-plans/{id:guid}/stages/{stageId:guid}/items")]
    [ProducesResponseType(typeof(PlanDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<PlanDto> AddItem(Guid id, Guid stageId, PlanItemInputDto request, CancellationToken ct) =>
        plans.AddItemAsync(id, stageId, request, ct);

    /// <summary>Change a line: another treatment re-prices it, the same treatment keeps the quoted price.</summary>
    [HttpPut("api/v1/dashboard/treatment-plans/{id:guid}/stages/{stageId:guid}/items/{itemId:guid}")]
    [ProducesResponseType(typeof(PlanDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<PlanDto> UpdateItem(Guid id, Guid stageId, Guid itemId, PlanItemInputDto request, CancellationToken ct) =>
        plans.UpdateItemAsync(id, stageId, itemId, request, ct);

    /// <summary>Remove a line from a stage.</summary>
    [HttpDelete("api/v1/dashboard/treatment-plans/{id:guid}/stages/{stageId:guid}/items/{itemId:guid}")]
    [ProducesResponseType(typeof(PlanDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<PlanDto> DeleteItem(Guid id, Guid stageId, Guid itemId, CancellationToken ct) =>
        plans.DeleteItemAsync(id, stageId, itemId, ct);
}
