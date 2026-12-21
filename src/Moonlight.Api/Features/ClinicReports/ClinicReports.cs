using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.ClinicReports;

/// <summary>
/// What a patient sends: one reason from the list, and their own words when they picked "something else". The clinic is in
/// the address, never in the body, so a report cannot be pointed at another clinic after the fact.
/// </summary>
public sealed record SubmitClinicReportDto(string? Reason, string? Details);

/// <summary>
/// The one thing the patient is told: the report arrived. No status, no reference and no promise of an outcome, because
/// the report goes to the platform and the clinic is never told it exists.
/// </summary>
public sealed record ClinicReportReceiptDto(bool Received);

/// <summary>
/// A patient's report about a clinic. It is written once by the patient and read in the console: one report per patient
/// per clinic per week, and five a day across every clinic, so a report stays a complaint the platform reads rather than a
/// way to flood it. The clinic is told nothing, before or after.
/// </summary>
public sealed class ClinicReportService(MoonlightDbContext db, CurrentUser current, FeatureService features, TimeProvider clock)
{
    /// <summary>Reports one account may send in one Cairo day, across every clinic.</summary>
    public const int DailyLimit = 5;

    /// <summary>The week and the day are the platform's own clock, not a clinic's: Cairo, where the platform runs.</summary>
    public static readonly TimeZoneInfo PlatformZone = ClinicTime.FindZone(Clinic.DefaultTimezone);

    public async Task<ClinicReportReceiptDto> SendAsync(string idOrSlug, SubmitClinicReportDto request, CancellationToken ct)
    {
        var clinic = await FindClinicAsync(idOrSlug, ct);
        // The switch is the clinic's own: while it is off the report is not accepted, and the apps show no link to send one.
        features.Require(FeatureKeys.ClinicReports, clinic.Id);

        var errors = new ValidationErrors();
        var reason = ParseReason(request.Reason, errors);
        errors.RequireText(request.Details, "details", 1000, required: false);
        if (reason == ClinicReportReason.Other && string.IsNullOrWhiteSpace(request.Details))
        {
            // "Something else" with no words about what is not a report, it is a tap.
            errors.Add("details", "details is required when reason is Other.");
        }

        errors.ThrowIfAny();

        var now = clock.GetUtcNow().UtcDateTime;
        var patientUserId = current.Id;
        var weekStart = WeekStartOf(now);

        // One report per patient per clinic per week. Asked here for the answer, and held again by the unique index below
        // when two taps arrive together.
        if (await db.ClinicReports.AsNoTracking()
                .AnyAsync(r => r.ClinicId == clinic.Id && r.PatientUserId == patientUserId && r.WeekStart == weekStart, ct))
        {
            throw new ApiException(ErrorCodes.ReportAlreadySent);
        }

        var today = ClinicTime.LocalDate(now, PlatformZone);
        var (dayStart, dayEnd) = ClinicTime.DayRangeUtc(today, today, PlatformZone);
        var sentToday = await db.ClinicReports.AsNoTracking()
            .CountAsync(r => r.PatientUserId == patientUserId && r.CreatedAt >= dayStart && r.CreatedAt < dayEnd, ct);
        if (sentToday >= DailyLimit)
        {
            throw new ApiException(ErrorCodes.ReportDailyLimit);
        }

        var report = new ClinicReport
        {
            ClinicId = clinic.Id,
            PatientUserId = patientUserId,
            Reason = reason,
            Details = string.IsNullOrWhiteSpace(request.Details) ? null : request.Details.Trim(),
            Status = ClinicReportStatus.New,
            WeekStart = weekStart,
            CreatedAt = now,
        };
        db.ClinicReports.Add(report);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            throw new ApiException(ErrorCodes.ReportAlreadySent);
        }

        return new ClinicReportReceiptDto(true);
    }

    /// <summary>The Saturday that starts the week this instant falls in, on the platform's own clock.</summary>
    public static DateOnly WeekStartOf(DateTime utc)
    {
        var local = ClinicTime.LocalDate(utc, PlatformZone);
        // Saturday is the first day of the week: Saturday is nought days back, Sunday one, and Friday six.
        var back = ((int)local.DayOfWeek - (int)DayOfWeek.Saturday + 7) % 7;
        return local.AddDays(-back);
    }

    // The clinic the report is about: by id or by slug, and only while it is on the platform.
    private async Task<Clinic> FindClinicAsync(string idOrSlug, CancellationToken ct)
    {
        var query = db.Clinics.AsNoTracking().Where(c => c.IsActive);
        var clinic = Guid.TryParse(idOrSlug, out var id)
            ? await query.FirstOrDefaultAsync(c => c.Id == id, ct)
            : await query.FirstOrDefaultAsync(c => c.Slug == idOrSlug, ct);
        return clinic ?? throw ApiException.NotFound();
    }

    // The reason is the list's own name. A number, an unknown word and a missing value are all one 400 with the field named.
    private static ClinicReportReason ParseReason(string? value, ValidationErrors errors)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            errors.Add("reason", "reason is required.");
            return ClinicReportReason.Other;
        }

        if (text.All(char.IsAsciiDigit) || !Enum.TryParse<ClinicReportReason>(text, ignoreCase: true, out var reason) || !Enum.IsDefined(reason))
        {
            errors.Add("reason", "reason must be one of the report reasons.");
            return ClinicReportReason.Other;
        }

        return reason;
    }
}

/// <summary>
/// Reporting a clinic. The patient is the only caller: the desk and the doctor have no way to send one, and the answer is
/// the same short receipt whether the report is the first or the fifth that week.
/// </summary>
[ApiController]
[Route("api/v1/clinics")]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status429TooManyRequests)]
public class ClinicReportsController(ClinicReportService reports) : ControllerBase
{
    /// <summary>
    /// Report a clinic: one reason from the list, plus the patient's own words when they picked "something else". One
    /// report per patient per clinic per week, five a day across every clinic, and 403 FEATURE_DISABLED while the clinic's
    /// reports switch is off. The report goes to the platform: the clinic is never told, so there is nothing to follow.
    /// </summary>
    [HttpPost("{idOrSlug}/reports")]
    [Authorize(Roles = Roles.Patient)]
    [ProducesResponseType(typeof(ClinicReportReceiptDto), StatusCodes.Status201Created)]
    public async Task<IActionResult> Send(string idOrSlug, SubmitClinicReportDto request, CancellationToken ct) =>
        StatusCode(StatusCodes.Status201Created, await reports.SendAsync(idOrSlug, request, ct));
}
