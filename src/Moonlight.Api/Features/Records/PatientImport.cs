using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Auth;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Team;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Records;

/// <summary>
/// One row of an import, as the admin sees it. Exactly four states, and nothing about whether a phone has an account on
/// the platform: <c>willBeAdded</c>, <c>duplicateInFile</c>, <c>alreadyInYourList</c>, <c>invalid</c>.
/// </summary>
/// <summary>
/// <c>Reason</c> is set only on an <c>invalid</c> row and says which of its two cells failed - <c>invalidName</c> or
/// <c>invalidPhone</c> - so the desk fixes that cell instead of reading the line again (B9, Dec 23, 2026).
/// </summary>
public sealed record PatientImportRowDto(int Row, string Name, string Phone, string State, string? Reason = null);

public sealed record PatientImportCountsDto(int WillBeAdded, int DuplicateInFile, int AlreadyInYourList, int Invalid);

/// <summary>The preview and the saved import answer in the same shape; <c>saved</c> is the only difference.</summary>
public sealed record PatientImportResultDto(bool Saved, PatientImportCountsDto Counts, IReadOnlyList<PatientImportRowDto> Rows);

/// <summary>
/// Import a patient list into the clinic's own roster. What a row's state depends on is the file and the clinic's own list
/// (its roster and the patients it has seen), read the same way whatever the file holds, so the answer for a phone with a
/// platform account is byte-for-byte the answer for one without. Nothing is linked to an account, nothing is sent to
/// anyone, and the commit works the rows out again itself rather than trusting a preview.
/// </summary>
public sealed class PatientImportService(MoonlightDbContext db, CurrentUser current, DashboardScope scope, TimeProvider clock)
{
    private const string RosterIndex = "ux_clinic_patients_clinic_phone";
    private const int MaxNameLength = 200;

    public async Task<PatientImportResultDto> PreviewAsync(IFormFile? file, CancellationToken ct)
    {
        var rows = await PatientImportFile.ReadAsync(file, ct);
        var (result, _) = await ClassifyAsync(rows, saved: false, ct);
        return result;
    }

    public async Task<PatientImportResultDto> CommitAsync(IFormFile? file, CancellationToken ct)
    {
        var rows = await PatientImportFile.ReadAsync(file, ct);
        var clinicId = scope.ClinicId;
        for (var attempt = 0; ; attempt++)
        {
            var (result, toAdd) = await ClassifyAsync(rows, saved: true, ct);
            var now = clock.GetUtcNow().UtcDateTime;
            foreach (var row in toAdd)
            {
                db.ClinicPatients.Add(new ClinicPatient
                {
                    ClinicId = clinicId,
                    DisplayName = row.Name,
                    Phone = row.Phone,
                    Source = ClinicPatientSource.Import,
                    AddedByUserId = current.Id,
                    AddedAt = now,
                });
            }

            // One audit row for the whole import: who, and the counts. Never a name and never a number.
            db.ClinicAuditLog.Add(ClinicAudit.Record(
                clinicId, current.Id, ClinicAudit.ClinicPatientEntity, Guid.NewGuid(), ClinicAudit.ClinicPatientImportedAction, now,
                after: new
                {
                    added = result.Counts.WillBeAdded,
                    duplicateInFile = result.Counts.DuplicateInFile,
                    alreadyInYourList = result.Counts.AlreadyInYourList,
                    invalid = result.Counts.Invalid,
                }));
            try
            {
                await db.SaveChangesAsync(ct);
                return result;
            }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation(RosterIndex))
            {
                // Another import landed the same phone a moment ago: work the rows out again against the new list.
                db.ChangeTracker.Clear();
                if (attempt >= 1)
                {
                    // Still conflicting after a second look: say so, so the desk tries again, instead of a 500.
                    throw new ApiException(ErrorCodes.PatientImportRetry);
                }
            }
        }
    }

    private async Task<(PatientImportResultDto Result, List<ImportRow> ToAdd)> ClassifyAsync(List<ImportRow> rows, bool saved, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        var parsed = rows.Select(r => (Row: r, Reason: InvalidReason(r, out var phone), Phone: phone)).ToList();
        var phones = parsed.Where(p => p.Reason is null).Select(p => p.Phone).Distinct().ToList();

        // The clinic's own list: its roster, and the phones of patients it has already seen. The same two reads run for
        // every file, whoever the phones belong to.
        var inRoster = await db.ClinicPatients.AsNoTracking()
            .Where(r => r.ClinicId == clinicId && phones.Contains(r.Phone))
            .Select(r => r.Phone).ToListAsync(ct);
        var seen = scope.Appointments().AsNoTracking();
        var visiting = await db.Users.AsNoTracking()
            .Where(u => phones.Contains(u.Phone) && seen.Any(a => a.PatientUserId == u.Id))
            .Select(u => u.Phone).ToListAsync(ct);
        var known = new HashSet<string>(inRoster.Concat(visiting));

        var inFile = new HashSet<string>();
        var toAdd = new List<ImportRow>();
        var dtos = new List<PatientImportRowDto>(parsed.Count);
        int added = 0, duplicate = 0, listed = 0, invalid = 0;
        foreach (var (row, reason, phone) in parsed)
        {
            string state;
            if (reason is not null)
            {
                state = "invalid";
                invalid++;
            }
            else if (known.Contains(phone))
            {
                state = "alreadyInYourList";
                listed++;
            }
            else if (!inFile.Add(phone))
            {
                state = "duplicateInFile";
                duplicate++;
            }
            else
            {
                state = "willBeAdded";
                added++;
                toAdd.Add(row with { Phone = phone });
            }

            dtos.Add(new PatientImportRowDto(row.Row, row.Name, reason is null ? phone : row.Phone, state, reason));
        }

        return (new PatientImportResultDto(saved, new PatientImportCountsDto(added, duplicate, listed, invalid), dtos), toAdd);
    }

    // Which half of the row failed, if either: the name first, because it is the cell the desk reads first.
    private static string? InvalidReason(ImportRow row, out string phone)
    {
        phone = "";
        var nameOk = row.Name.Length is > 0 and <= MaxNameLength && !row.Name.Any(char.IsControl);
        var phoneOk = PhoneNumber.TryNormalize(row.Phone, out phone);
        if (!nameOk)
        {
            return "invalidName";
        }

        return phoneOk ? null : "invalidPhone";
    }
}
