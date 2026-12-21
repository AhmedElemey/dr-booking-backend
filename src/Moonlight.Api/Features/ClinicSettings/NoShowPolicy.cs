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

namespace Moonlight.Api.Features.ClinicSettings;

/// <summary>
/// The clinic's no-show rule as its admin reads it: how many no-shows inside the window put a patient on the red list,
/// whether the rule blocks the patient by itself, and how many patients are over the limit right now.
/// </summary>
public sealed record NoShowPolicyDto(int Limit, int WindowMonths, bool AutoBlock, int PatientsOverLimit);

/// <summary>The rule to save. The screen sends the three values together, so each one is required.</summary>
public sealed record UpdateNoShowPolicyDto(int? Limit, int? WindowMonths, bool? AutoBlock);

/// <summary>
/// The clinic's no-show rule: the three columns on the clinic, the window the count runs over, and the block the rule
/// makes on its own. The count is never stored: it is read from the clinic's visits closed as a no-show inside the
/// window, so a no-show the desk corrected back to Completed stops counting the moment it is corrected and the
/// correction row keeps the history (Ahmed, Dec 21, 2026). The count belongs to the account, so the visits booked for
/// a family member count with the patient's own, exactly like the block covers the whole account.
/// </summary>
public static class NoShowRule
{
    public const int MinLimit = 1;
    public const int MaxLimit = 20;
    public const int MinWindowMonths = 1;
    public const int MaxWindowMonths = 24;

    /// <summary>When the window opens: the clinic's own day, N months back.</summary>
    public static DateTime WindowStartUtc(Clinic clinic, DateTime now)
    {
        var zone = ClinicTime.FindZone(clinic.Timezone);
        var today = ClinicTime.LocalDate(now, zone);
        return ClinicTime.StartOfDayUtc(today.AddMonths(-clinic.NoShowWindowMonths), zone);
    }

    /// <summary>The reason written on a block the rule makes, in the clinic's own words.</summary>
    public static string Reason(int count, int windowMonths) => $"غياب متكرر: {count} في آخر {windowMonths} شهور";

    /// <summary>One account's no-shows inside the window, at this clinic.</summary>
    public static Task<int> CountAsync(MoonlightDbContext db, Clinic clinic, Guid patientUserId, DateTime now, CancellationToken ct)
    {
        var clinicId = clinic.Id;
        var start = WindowStartUtc(clinic, now);
        return db.Appointments.AsNoTracking().CountAsync(
            a => a.ClinicId == clinicId && a.PatientUserId == patientUserId && a.Status == AppointmentStatus.NoShow && a.Slot!.StartsAt >= start,
            ct);
    }

    /// <summary>The same count for a page of patients, in one query.</summary>
    public static async Task<Dictionary<Guid, int>> CountsAsync(
        MoonlightDbContext db, Clinic clinic, IReadOnlyCollection<Guid> patientIds, DateTime now, CancellationToken ct)
    {
        if (patientIds.Count == 0)
        {
            return [];
        }

        var clinicId = clinic.Id;
        var start = WindowStartUtc(clinic, now);
        return await db.Appointments.AsNoTracking()
            .Where(a => a.ClinicId == clinicId && patientIds.Contains(a.PatientUserId)
                && a.Status == AppointmentStatus.NoShow && a.Slot!.StartsAt >= start)
            .GroupBy(a => a.PatientUserId)
            .Select(g => new { PatientUserId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.PatientUserId, x => x.Count, ct);
    }

    /// <summary>The no-shows inside the window, newest first, so the file says what the count is made of.</summary>
    public static async Task<List<Appointment>> InWindowAsync(
        MoonlightDbContext db, Clinic clinic, Guid patientUserId, DateTime now, CancellationToken ct)
    {
        var clinicId = clinic.Id;
        var start = WindowStartUtc(clinic, now);
        return await db.Appointments.AsNoTracking()
            .Include(a => a.Slot!).ThenInclude(s => s.Doctor)
            .Where(a => a.ClinicId == clinicId && a.PatientUserId == patientUserId
                && a.Status == AppointmentStatus.NoShow && a.Slot!.StartsAt >= start)
            .OrderByDescending(a => a.Slot!.StartsAt).ThenBy(a => a.Id)
            .Take(100)
            .ToListAsync(ct);
    }
}

/// <summary>
/// The clinic's no-show settings: the limit, the window and whether the rule blocks on its own. The clinic admin's own
/// screen, the same as the deposit amount; reception reads the badge the rule puts on a patient but never the rule.
/// </summary>
public sealed class NoShowPolicyService(MoonlightDbContext db, DashboardScope scope, CurrentUser current, TimeProvider clock)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<NoShowPolicyDto> GetAsync(CancellationToken ct)
    {
        await scope.RequireClinicAdminAsync(ct);
        return await ToDtoAsync(await scope.RequireClinicAsync(ct), ct);
    }

    public async Task<NoShowPolicyDto> UpdateAsync(UpdateNoShowPolicyDto request, CancellationToken ct)
    {
        await scope.RequireClinicAdminAsync(ct);
        new ValidationErrors()
            .Require(request.Limit is { } limit && limit >= NoShowRule.MinLimit && limit <= NoShowRule.MaxLimit, "limit",
                $"limit must be between {NoShowRule.MinLimit} and {NoShowRule.MaxLimit}.")
            .Require(request.WindowMonths is { } months && months >= NoShowRule.MinWindowMonths && months <= NoShowRule.MaxWindowMonths, "windowMonths",
                $"windowMonths must be between {NoShowRule.MinWindowMonths} and {NoShowRule.MaxWindowMonths}.")
            .Require(request.AutoBlock is not null, "autoBlock", "autoBlock is required.")
            .ThrowIfAny();

        var clinic = await scope.RequireClinicAsync(ct);
        var before = new { limit = clinic.NoShowLimit, windowMonths = clinic.NoShowWindowMonths, autoBlock = clinic.NoShowAutoBlock };
        clinic.NoShowLimit = request.Limit!.Value;
        clinic.NoShowWindowMonths = request.WindowMonths!.Value;
        clinic.NoShowAutoBlock = request.AutoBlock!.Value;

        // A save that changes nothing writes nothing, the same rule the switches follow.
        if (before.limit != clinic.NoShowLimit || before.windowMonths != clinic.NoShowWindowMonths || before.autoBlock != clinic.NoShowAutoBlock)
        {
            db.ClinicAuditLog.Add(ClinicAudit.Record(
                clinic.Id, current.Id, ClinicAudit.ClinicEntity, clinic.Id, ClinicAudit.NoShowPolicyChangedAction, Now,
                before,
                new { limit = clinic.NoShowLimit, windowMonths = clinic.NoShowWindowMonths, autoBlock = clinic.NoShowAutoBlock }));
            await db.SaveChangesAsync(ct);
        }

        return await ToDtoAsync(clinic, ct);
    }

    private async Task<NoShowPolicyDto> ToDtoAsync(Clinic clinic, CancellationToken ct)
    {
        // How many patients are over the limit right now: the same count the patient list badges, read once for the clinic.
        var start = NoShowRule.WindowStartUtc(clinic, Now);
        var over = await db.Appointments.AsNoTracking()
            .Where(a => a.ClinicId == clinic.Id && a.Status == AppointmentStatus.NoShow && a.Slot!.StartsAt >= start)
            .GroupBy(a => a.PatientUserId)
            .Select(g => new { PatientUserId = g.Key, Count = g.Count() })
            .CountAsync(x => x.Count >= clinic.NoShowLimit, ct);
        return new NoShowPolicyDto(clinic.NoShowLimit, clinic.NoShowWindowMonths, clinic.NoShowAutoBlock, over);
    }
}

[ApiController]
[Route("api/v1/dashboard/settings/no-show")]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.NoShowRule)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class NoShowSettingsController(NoShowPolicyService policy) : ControllerBase
{
    /// <summary>The clinic's no-show rule and how many patients are over it right now. Clinic admin only (reception gets 403).</summary>
    [HttpGet]
    [Authorize(Policy = ClinicAdminPolicy.Name)]
    [ProducesResponseType(typeof(NoShowPolicyDto), StatusCodes.Status200OK)]
    public Task<NoShowPolicyDto> Get(CancellationToken ct) => policy.GetAsync(ct);

    /// <summary>
    /// Save the rule: the limit is 1 to 20 and the window 1 to 24 months. Clinic admin only, and a change leaves a clinic
    /// audit row with both values.
    /// </summary>
    [HttpPut]
    [Authorize(Policy = ClinicAdminPolicy.Name)]
    [ProducesResponseType(typeof(NoShowPolicyDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    public Task<NoShowPolicyDto> Update(UpdateNoShowPolicyDto request, CancellationToken ct) => policy.UpdateAsync(request, ct);
}
