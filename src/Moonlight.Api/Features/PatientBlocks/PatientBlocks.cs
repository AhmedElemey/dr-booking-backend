using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Appointments;
using Moonlight.Api.Features.Auth;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;
using Moonlight.Api.Features.Team;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.PatientBlocks;

/// <summary>
/// One patient the clinic has blocked: the account the block covers (family members included), the reason in the clinic's
/// own words, who blocked them and when, and the bookings still to come at this clinic, which stay until the clinic
/// cancels them.
/// </summary>
public sealed record BlockedPatientDto(
    Guid PatientUserId,
    string? FullName,
    string Phone,
    string Reason,
    PatientBlockSource Source,
    Guid? BlockedByUserId,
    string? BlockedByName,
    DateTime BlockedAt,
    int UpcomingCount);

/// <summary>Whether one patient is blocked at this clinic, and why. The reason is for the clinic admin only.</summary>
public sealed record PatientBlockStateDto(
    bool Blocked,
    string? Reason,
    PatientBlockSource? Source,
    Guid? BlockedByUserId,
    string? BlockedByName,
    DateTime? BlockedAt);

/// <summary>The clinic's reason for blocking the patient. Required.</summary>
public sealed record BlockPatientDto(string? Reason);

/// <summary>Why the clinic lifted the block. Optional.</summary>
public sealed record UnblockPatientDto(string? Note);

/// <summary>The reason recorded on every booking this cancels. Optional.</summary>
public sealed record CancelBlockedUpcomingDto(string? Reason);

/// <summary>How many of the patient's bookings the clinic cancelled.</summary>
public sealed record CancelBlockedUpcomingResultDto(int Cancelled);

/// <summary>
/// The question every booking path asks: does this clinic refuse new bookings from this account right now? It reads the
/// table directly so the booking code does not depend on the service that writes the blocks.
/// </summary>
public static class PatientBlockGuard
{
    public static Task<bool> IsBlockedAsync(MoonlightDbContext db, Guid clinicId, Guid patientUserId, CancellationToken ct) =>
        db.PatientClinicBlocks.AsNoTracking()
            .AnyAsync(b => b.ClinicId == clinicId && b.PatientUserId == patientUserId && b.IsActive, ct);
}

/// <summary>
/// A clinic's blocks on its own patients: who is blocked and why, blocking, lifting the block, and cancelling the bookings
/// the patient already has. A block never touches the patient's file, their past visits or their money; it only stops the
/// clinic taking new bookings from that account, and it is lifted the same way it was made.
/// </summary>
public sealed class PatientBlockService(
    MoonlightDbContext db,
    CurrentUser current,
    DashboardScope scope,
    AppointmentService appointments,
    PermissionService permissions,
    TimeProvider clock)
{
    // The unique index that keeps one row per patient per clinic; a second block racing the first hits it.
    private const string BlockIndex = "ux_patient_clinic_blocks_clinic_patient";

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<List<BlockedPatientDto>> ListAsync(CancellationToken ct)
    {
        await scope.RequireClinicAdminAsync(ct);
        var clinicId = scope.ClinicId;
        var now = Now;
        var blocks = await db.PatientClinicBlocks.AsNoTracking()
            .Where(b => b.ClinicId == clinicId && b.IsActive)
            .OrderByDescending(b => b.BlockedAt).ThenBy(b => b.Id)
            .ToListAsync(ct);
        if (blocks.Count == 0)
        {
            return [];
        }

        var patientIds = blocks.Select(b => b.PatientUserId).Distinct().ToList();
        var actorIds = blocks.Where(b => b.BlockedByUserId is not null).Select(b => b.BlockedByUserId!.Value).Distinct().ToList();
        var patients = await db.Users.AsNoTracking()
            .Where(u => patientIds.Contains(u.Id))
            .Select(u => new { u.Id, u.FullName, u.Phone, u.IsActive })
            .ToDictionaryAsync(u => u.Id, ct);
        var actors = await db.Users.AsNoTracking()
            .Where(u => actorIds.Contains(u.Id))
            .Select(u => new { u.Id, u.FullName })
            .ToDictionaryAsync(u => u.Id, ct);
        // The bookings that are still to come at this clinic: they stay after a block, and the admin decides whether to cancel them.
        var upcoming = await db.Appointments.AsNoTracking()
            .Where(a => a.ClinicId == clinicId && patientIds.Contains(a.PatientUserId)
                && (a.Status == AppointmentStatus.Confirmed || a.Status == AppointmentStatus.Pending)
                && a.Slot!.StartsAt > now)
            .GroupBy(a => a.PatientUserId)
            .Select(g => new { PatientUserId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.PatientUserId, x => x.Count, ct);

        var phoneVisible = await permissions.HasAsync(PermissionKeys.PatientsPhone, ct);
        return blocks.Select(b =>
        {
            patients.TryGetValue(b.PatientUserId, out var patient);
            var actorName = b.BlockedByUserId is { } actorId && actors.TryGetValue(actorId, out var actor) ? actor.FullName : null;
            return new BlockedPatientDto(
                b.PatientUserId,
                patient?.FullName,
                PatientPhoneField.For(patient?.Phone, patient?.IsActive ?? true, phoneVisible),
                b.Reason,
                b.Source,
                b.BlockedByUserId,
                actorName,
                b.BlockedAt,
                upcoming.GetValueOrDefault(b.PatientUserId));
        }).ToList();
    }

    public async Task<PatientBlockStateDto> StateAsync(Guid patientUserId, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        var block = await db.PatientClinicBlocks.AsNoTracking()
            .Where(b => b.ClinicId == clinicId && b.PatientUserId == patientUserId && b.IsActive)
            .FirstOrDefaultAsync(ct);
        if (block is null)
        {
            // A patient this clinic never had is a 404 rather than "not blocked", so a user id cannot be probed here.
            await RequireClinicPatientAsync(patientUserId, ct);
            return new PatientBlockStateDto(false, null, null, null, null, null);
        }

        // Reception sees the badge, not the clinic's words about the patient (Ahmed, Dec 21, 2026).
        var isAdmin = scope.IsClinicAdmin;
        string? actorName = null;
        if (block.BlockedByUserId is { } actorId)
        {
            actorName = await db.Users.AsNoTracking().Where(u => u.Id == actorId).Select(u => u.FullName).FirstOrDefaultAsync(ct);
        }

        return new PatientBlockStateDto(true, isAdmin ? block.Reason : null, block.Source, block.BlockedByUserId, actorName, block.BlockedAt);
    }

    public async Task<BlockedPatientDto> BlockAsync(Guid patientUserId, BlockPatientDto request, CancellationToken ct)
    {
        await scope.RequireClinicAdminAsync(ct);
        new ValidationErrors().RequireText(request.Reason, "reason", 500).ThrowIfAny();
        var clinicId = scope.ClinicId;
        var reason = request.Reason!.Trim();
        await RequireClinicPatientAsync(patientUserId, ct);

        var now = Now;
        var block = await db.PatientClinicBlocks.FirstOrDefaultAsync(b => b.ClinicId == clinicId && b.PatientUserId == patientUserId, ct);
        if (block is { IsActive: true })
        {
            throw new ApiException(ErrorCodes.PatientAlreadyBlocked);
        }

        if (block is null)
        {
            block = new PatientClinicBlock
            {
                ClinicId = clinicId,
                PatientUserId = patientUserId,
                Reason = reason,
                IsActive = true,
                Source = PatientBlockSource.Manual,
                BlockedByUserId = current.Id,
                BlockedAt = now,
            };
            db.PatientClinicBlocks.Add(block);
        }
        else
        {
            // The same row takes the new block: one row per patient per clinic, and the audit log holds each round.
            block.Reason = reason;
            block.IsActive = true;
            block.Source = PatientBlockSource.Manual;
            block.BlockedByUserId = current.Id;
            block.BlockedAt = now;
            block.RevokedByUserId = null;
            block.RevokedAt = null;
            block.RevokeNote = null;
        }

        db.ClinicAuditLog.Add(ClinicAudit.Record(
            clinicId, current.Id, ClinicAudit.PatientBlockEntity, patientUserId, ClinicAudit.PatientBlockedAction, now,
            after: new { reason, source = PatientBlockSource.Manual.ToString() },
            reason: reason));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation(BlockIndex))
        {
            // Two blocks for one patient landed at once and the unique index refused the second: it is the same answer the
            // read above gives a moment later, not a 500.
            throw new ApiException(ErrorCodes.PatientAlreadyBlocked);
        }

        var patient = await db.Users.AsNoTracking().Where(u => u.Id == patientUserId).Select(u => new { u.FullName, u.Phone, u.IsActive }).FirstOrDefaultAsync(ct);
        var phoneVisible = await permissions.HasAsync(PermissionKeys.PatientsPhone, ct);
        return new BlockedPatientDto(
            patientUserId,
            patient?.FullName,
            PatientPhoneField.For(patient?.Phone, patient?.IsActive ?? true, phoneVisible),
            block.Reason,
            block.Source,
            block.BlockedByUserId,
            await ActorNameAsync(block.BlockedByUserId, ct),
            block.BlockedAt,
            await UpcomingCountAsync(patientUserId, ct));
    }

    public async Task<PatientBlockStateDto> UnblockAsync(Guid patientUserId, UnblockPatientDto request, CancellationToken ct)
    {
        await scope.RequireClinicAdminAsync(ct);
        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        if (note is { Length: > 300 })
        {
            throw ApiException.Validation("note", "note must be at most 300 characters.");
        }

        var clinicId = scope.ClinicId;
        await RequireClinicPatientAsync(patientUserId, ct);
        var block = await db.PatientClinicBlocks
            .FirstOrDefaultAsync(b => b.ClinicId == clinicId && b.PatientUserId == patientUserId && b.IsActive, ct)
            ?? throw new ApiException(
                ErrorCodes.InvalidTransition,
                "This patient is not blocked at this clinic.",
                "هذا المريض غير محظور في هذه العيادة.");

        var now = Now;
        block.IsActive = false;
        block.RevokedByUserId = current.Id;
        block.RevokedAt = now;
        block.RevokeNote = note;
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            clinicId, current.Id, ClinicAudit.PatientBlockEntity, patientUserId, ClinicAudit.PatientUnblockedAction, now,
            before: new { reason = block.Reason },
            after: new { note },
            reason: note ?? block.Reason));
        await db.SaveChangesAsync(ct);
        return new PatientBlockStateDto(false, null, null, null, null, null);
    }

    /// <summary>
    /// Cancels the patient's bookings still to come at this clinic through the ordinary clinic cancellation, so the slot
    /// frees, any money on it is refunded, and the patient gets the same cancellation message as any other. The block is
    /// never mentioned in it.
    /// </summary>
    public async Task<CancelBlockedUpcomingResultDto> CancelUpcomingAsync(Guid patientUserId, CancelBlockedUpcomingDto request, CancellationToken ct)
    {
        await scope.RequireClinicAdminAsync(ct);
        var reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
        if (reason is { Length: > 500 })
        {
            throw ApiException.Validation("reason", "reason must be at most 500 characters.");
        }

        var clinicId = scope.ClinicId;
        await RequireClinicPatientAsync(patientUserId, ct);
        var now = Now;
        var upcoming = await db.Appointments.AsNoTracking()
            .Where(a => a.ClinicId == clinicId && a.PatientUserId == patientUserId
                && (a.Status == AppointmentStatus.Confirmed || a.Status == AppointmentStatus.Pending)
                && a.Slot!.StartsAt > now)
            .OrderBy(a => a.Slot!.StartsAt).ThenBy(a => a.Id)
            .Select(a => new { a.Id, a.Status })
            .ToListAsync(ct);

        var cancelled = 0;
        foreach (var row in upcoming)
        {
            try
            {
                // A pending booking is cancelled the way the desk rejects one; a confirmed one the way it cancels one.
                if (row.Status == AppointmentStatus.Pending)
                {
                    await appointments.DashboardRejectAsync(row.Id, reason, ct);
                }
                else
                {
                    await appointments.DashboardCancelAsync(row.Id, reason, ct);
                }

                cancelled++;
            }
            catch (ApiException ex) when (ex.Code == ErrorCodes.InvalidTransition)
            {
                // The visit started, or someone cancelled it, between the read and the cancel: it is no longer upcoming.
            }
        }

        return new CancelBlockedUpcomingResultDto(cancelled);
    }

    // The clinic's own patients only: a user id the clinic never had is a 404, the same answer every dashboard route gives.
    private async Task RequireClinicPatientAsync(Guid patientUserId, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        var known = await db.Appointments.AsNoTracking().AnyAsync(a => a.ClinicId == clinicId && a.PatientUserId == patientUserId, ct)
            || await db.PatientRecordEntries.AsNoTracking().AnyAsync(r => r.ClinicId == clinicId && r.PatientUserId == patientUserId, ct)
            || await db.PatientClinicBlocks.AsNoTracking().AnyAsync(b => b.ClinicId == clinicId && b.PatientUserId == patientUserId, ct);
        if (!known)
        {
            throw ApiException.NotFound();
        }
    }

    private async Task<int> UpcomingCountAsync(Guid patientUserId, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        var now = Now;
        return await db.Appointments.AsNoTracking().CountAsync(a =>
            a.ClinicId == clinicId && a.PatientUserId == patientUserId
            && (a.Status == AppointmentStatus.Confirmed || a.Status == AppointmentStatus.Pending)
            && a.Slot!.StartsAt > now, ct);
    }

    private async Task<string?> ActorNameAsync(Guid? userId, CancellationToken ct) =>
        userId is { } id ? await db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => u.FullName).FirstOrDefaultAsync(ct) : null;

}

[ApiController]
[Route("api/v1/dashboard/patient-blocks")]
[Authorize(Roles = Roles.Dashboard)]
[RequireFeature(FeatureKeys.PatientBlock)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class PatientBlocksController(PatientBlockService blocks) : ControllerBase
{
    /// <summary>The patients this clinic blocks right now, newest first, with the reason and the bookings still to come.</summary>
    [HttpGet]
    [Authorize(Policy = ClinicAdminPolicy.Name)]
    [ProducesResponseType(typeof(List<BlockedPatientDto>), StatusCodes.Status200OK)]
    public Task<List<BlockedPatientDto>> List(CancellationToken ct) => blocks.ListAsync(ct);

    /// <summary>
    /// Whether one patient is blocked at this clinic. The reason is answered to the clinic admin only: reception sees the
    /// badge, not the clinic's words about the patient.
    /// </summary>
    [HttpGet("{patientUserId:guid}")]
    [ProducesResponseType(typeof(PatientBlockStateDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<PatientBlockStateDto> State(Guid patientUserId, CancellationToken ct) => blocks.StateAsync(patientUserId, ct);

    /// <summary>Block a patient of this clinic from booking here again. The reason is required and goes into the audit log.</summary>
    [HttpPost("{patientUserId:guid}")]
    [Authorize(Policy = ClinicAdminPolicy.Name)]
    [ProducesResponseType(typeof(BlockedPatientDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Block(Guid patientUserId, BlockPatientDto request, CancellationToken ct)
    {
        var created = await blocks.BlockAsync(patientUserId, request, ct);
        return Created($"/api/v1/dashboard/patient-blocks/{patientUserId}", created);
    }

    /// <summary>Lift the block. The note is optional and goes into the audit log with the block's own reason.</summary>
    [HttpPost("{patientUserId:guid}/unblock")]
    [Authorize(Policy = ClinicAdminPolicy.Name)]
    [ProducesResponseType(typeof(PatientBlockStateDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<PatientBlockStateDto> Unblock(Guid patientUserId, UnblockPatientDto? request, CancellationToken ct) =>
        blocks.UnblockAsync(patientUserId, request ?? new UnblockPatientDto(null), ct);

    /// <summary>
    /// Cancel every booking the patient still has at this clinic, through the ordinary clinic cancellation: the patient is
    /// told the visit was cancelled, and the block is never mentioned. Answers how many were cancelled.
    /// </summary>
    [HttpPost("{patientUserId:guid}/cancel-upcoming")]
    [Authorize(Policy = ClinicAdminPolicy.Name)]
    [ProducesResponseType(typeof(CancelBlockedUpcomingResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<CancelBlockedUpcomingResultDto> CancelUpcoming(Guid patientUserId, CancelBlockedUpcomingDto? request, CancellationToken ct) =>
        blocks.CancelUpcomingAsync(patientUserId, request ?? new CancelBlockedUpcomingDto(null), ct);
}
