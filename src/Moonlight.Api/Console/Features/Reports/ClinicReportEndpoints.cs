using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Console.Features.Audit;
using Moonlight.Api.Domain;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Console.Features.Reports;

/// <summary>
/// One report as the console's reports screen lists it: which clinic, why, when, where it stands, and who reported. The
/// patient's name and phone are here because this is the only place they exist for a report: the clinic never sees them.
/// </summary>
public sealed record ClinicReportRowDto(
    Guid Id,
    Guid ClinicId,
    string? ClinicNameAr,
    string? ClinicNameEn,
    string? ClinicSlug,
    string? PatientName,
    string PatientPhone,
    ClinicReportReason Reason,
    string? Details,
    ClinicReportStatus Status,
    DateOnly WeekStart,
    DateTime CreatedAt,
    Guid? HandledByPlatformAdminId,
    string? HandledBy,
    DateTime? HandledAt,
    string? InternalNote);

/// <summary>How many reports stand in each state: the console's menu counter reads the first number.</summary>
public sealed record ClinicReportCountsDto(int New, int Reviewed, int Closed, int Total);

/// <summary>The console's move on a report: the new state, and a note for the next admin who opens it.</summary>
public sealed record ClinicReportStatusDto(string? Status, string? Note);

/// <summary>
/// The console's side of patient reports: read them, one by one, and move them through new, reviewed and closed. Nothing
/// here is reachable from a clinic: a report is the platform's own record of what a patient said, and the clinic is never
/// told it exists.
/// </summary>
public sealed class ClinicReportAdminService(MoonlightDbContext db, CurrentUser current, AuditLog audit, TimeProvider clock)
{
    /// <summary>Reports are filtered and counted on the platform's own clock (Cairo), the one their weeks follow.</summary>
    public static readonly TimeZoneInfo PlatformZone = ClinicTime.FindZone(Clinic.DefaultTimezone);

    public async Task<PagedResult<ClinicReportRowDto>> ListAsync(
        PageRequest page,
        string? status,
        Guid? clinicId,
        string? from,
        string? to,
        CancellationToken ct)
    {
        var errors = new ValidationErrors();
        var wanted = ParseStatus(status, errors);
        var fromDate = ParseDate(from, "from", errors);
        var toDate = ParseDate(to, "to", errors);
        errors.ThrowIfAny();

        var query = db.ClinicReports.AsNoTracking();
        if (wanted is { } state)
        {
            query = query.Where(r => r.Status == state);
        }

        if (clinicId is { } id)
        {
            query = query.Where(r => r.ClinicId == id);
        }

        if (fromDate is { } start)
        {
            var startUtc = ClinicTime.StartOfDayUtc(start, PlatformZone);
            query = query.Where(r => r.CreatedAt >= startUtc);
        }

        if (toDate is { } end)
        {
            // The last day is included whole: the filter is a day the admin picked, not an instant.
            var endUtc = ClinicTime.StartOfDayUtc(end.AddDays(1), PlatformZone);
            query = query.Where(r => r.CreatedAt < endUtc);
        }

        // Newest first: a report is read soon after it arrives, and the ones nobody has opened are what the counter counts.
        var ordered = query.OrderByDescending(r => r.CreatedAt).ThenBy(r => r.Id);
        return await ordered.ToPagedAsync(page, rows => RowsAsync(rows, ct), ct);
    }

    public async Task<ClinicReportRowDto> GetAsync(Guid id, CancellationToken ct)
    {
        var report = await db.ClinicReports.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct) ?? throw ApiException.NotFound();
        var rows = await RowsAsync([report], ct);
        return rows[0];
    }

    public async Task<ClinicReportCountsDto> CountsAsync(CancellationToken ct)
    {
        var counts = await db.ClinicReports.AsNoTracking()
            .GroupBy(r => r.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        var byStatus = counts.ToDictionary(c => c.Status, c => c.Count);
        var newCount = byStatus.GetValueOrDefault(ClinicReportStatus.New);
        var reviewed = byStatus.GetValueOrDefault(ClinicReportStatus.Reviewed);
        var closed = byStatus.GetValueOrDefault(ClinicReportStatus.Closed);
        return new ClinicReportCountsDto(newCount, reviewed, closed, newCount + reviewed + closed);
    }

    /// <summary>
    /// Move a report to another state, with the admin's name and the time written on it and one audit row for the change.
    /// The note is the console's own: it is kept on the report and never travels to the clinic.
    /// </summary>
    public async Task<ClinicReportRowDto> SetStatusAsync(Guid id, ClinicReportStatusDto request, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        var status = ParseStatus(request.Status, errors);
        errors.RequireText(request.Note, "note", 1000, required: false);
        if (status is null)
        {
            // A missing state is already reported; the rest of the request is checked so one answer carries every problem.
            errors.Add("status", "status is required.");
        }

        errors.ThrowIfAny();

        var report = await db.ClinicReports.FirstOrDefaultAsync(r => r.Id == id, ct) ?? throw ApiException.NotFound();
        var from = report.Status;
        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        report.Status = status!.Value;
        report.HandledByPlatformAdminId = current.Id;
        report.HandledAt = clock.GetUtcNow().UtcDateTime;
        if (note is not null)
        {
            report.InternalNote = note;
        }

        audit.Add(await ActorAsync(ct), "clinicReport.status", report.ClinicId, new
        {
            reportId = report.Id,
            from = from.ToString(),
            to = report.Status.ToString(),
            note,
        });
        await db.SaveChangesAsync(ct);
        return await GetAsync(id, ct);
    }

    private async Task<IReadOnlyList<ClinicReportRowDto>> RowsAsync(IReadOnlyList<ClinicReport> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var clinicIds = rows.Select(r => r.ClinicId).Distinct().ToList();
        var patientIds = rows.Select(r => r.PatientUserId).Distinct().ToList();
        var handlerIds = rows.Where(r => r.HandledByPlatformAdminId is not null).Select(r => r.HandledByPlatformAdminId!.Value).Distinct().ToList();
        var clinics = await db.Clinics.AsNoTracking()
            .Where(c => clinicIds.Contains(c.Id))
            .Select(c => new { c.Id, c.NameAr, c.NameEn, c.Slug })
            .ToDictionaryAsync(c => c.Id, ct);
        var patients = await db.Users.AsNoTracking()
            .Where(u => patientIds.Contains(u.Id))
            .Select(u => new { u.Id, u.FullName, u.Phone, u.IsActive })
            .ToDictionaryAsync(u => u.Id, ct);
        var handlers = await db.Users.AsNoTracking()
            .Where(u => handlerIds.Contains(u.Id))
            .Select(u => new { u.Id, u.Email })
            .ToDictionaryAsync(u => u.Id, ct);

        return rows.Select(r =>
        {
            clinics.TryGetValue(r.ClinicId, out var clinic);
            patients.TryGetValue(r.PatientUserId, out var patient);
            var handler = r.HandledByPlatformAdminId is { } handlerId && handlers.TryGetValue(handlerId, out var found) ? found.Email : null;
            return new ClinicReportRowDto(
                r.Id,
                r.ClinicId,
                clinic?.NameAr,
                clinic?.NameEn,
                clinic?.Slug,
                patient?.FullName,
                PhoneOf(patient?.Phone, patient?.IsActive ?? true),
                r.Reason,
                r.Details,
                r.Status,
                r.WeekStart,
                r.CreatedAt,
                r.HandledByPlatformAdminId,
                handler,
                r.HandledAt,
                r.InternalNote);
        }).ToList();
    }

    // A deleted account keeps its row under a masked phone: the console never shows that mask as a number.
    private static string PhoneOf(string? phone, bool isActive) =>
        phone is null ? "" : !isActive && phone.StartsWith('~') ? "" : phone;

    /// <summary>The console admin behind this call, as the audit trail names them: their email, never a bare id.</summary>
    private async Task<string> ActorAsync(CancellationToken ct) =>
        await db.Users.AsNoTracking().Where(u => u.Id == current.Id).Select(u => u.Email).FirstOrDefaultAsync(ct)
        ?? current.Id.ToString();

    private static ClinicReportStatus? ParseStatus(string? value, ValidationErrors errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!Enum.TryParse<ClinicReportStatus>(value.Trim(), ignoreCase: true, out var status) || !Enum.IsDefined(status))
        {
            errors.Add("status", "status must be New, Reviewed or Closed.");
            return null;
        }

        return status;
    }

    private static DateOnly? ParseDate(string? value, string field, ValidationErrors errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date))
        {
            errors.Add(field, $"{field} must be a date formatted yyyy-MM-dd.");
            return null;
        }

        return date;
    }
}

public static class ClinicReportEndpoints
{
    public static void MapClinicReports(this RouteGroupBuilder api)
    {
        var reports = api.MapGroup("reports").WithTags("Reports");

        // Every report, newest first, filtered by state, clinic and the days it arrived on.
        reports.MapGet("", (ClinicReportAdminService service, int? page, int? pageSize, string? status, Guid? clinicId, string? from, string? to, CancellationToken ct) =>
            service.ListAsync(PageRequest.Create(page, pageSize), status, clinicId, from, to, ct));

        // The counts behind the menu's "new" counter: read on every console page, so it is one grouped query.
        reports.MapGet("counts", (ClinicReportAdminService service, CancellationToken ct) => service.CountsAsync(ct));

        reports.MapGet("{id:guid}", (Guid id, ClinicReportAdminService service, CancellationToken ct) => service.GetAsync(id, ct));

        // New, reviewed or closed, with the console's own note; the change and who made it are written down.
        reports.MapPost("{id:guid}/status", (Guid id, ClinicReportStatusDto request, ClinicReportAdminService service, CancellationToken ct) =>
            service.SetStatusAsync(id, request, ct));
    }
}
