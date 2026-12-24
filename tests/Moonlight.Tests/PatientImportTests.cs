using System.Text;

using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Permissions;

namespace Moonlight.Tests;

// F6.2 (issue #290): import a patient list into the clinic's own roster, preview then save. The binding rules: four row
// states only; the answer for a phone with a platform account is byte-identical to one without; nothing is linked and
// nothing is sent; one audit row per import without names or numbers.
public class PatientImportTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Preview = "/api/v1/dashboard/patients/import/preview";
    private const string Commit = "/api/v1/dashboard/patients/import";

    private static async Task<(int Status, string Text)> PostFileAsync(Session session, string url, byte[] bytes, string fileName)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(bytes), "file", fileName);
        using var response = await session.Client.PostAsync(url, form);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static Task<(int Status, string Text)> PostCsvAsync(Session session, string url, string csv) =>
        PostFileAsync(session, url, Encoding.UTF8.GetBytes(csv), "patients.csv");

    private static System.Text.Json.JsonElement Parse(string text) => System.Text.Json.JsonDocument.Parse(text).RootElement.Clone();

    private static string[] States(string text) =>
        [.. Parse(text).GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("state").GetString()!)];

    private Task<int> RosterCountAsync(Guid? clinicId = null) =>
        World.WithDbAsync(d => d.ClinicPatients.CountAsync(r => r.ClinicId == (clinicId ?? Clinic.Id)));

    [Fact]
    public async Task The_preview_names_four_states_and_saves_nothing()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromHours(2)));
        var csv = "name,phone\n"
            + "منى,01012345601\n"      // will be added
            + "منى تانية,+201012345601\n" // same phone, other spelling: duplicate in file
            + $"{patient.User!.FullName ?? "زائر"},{patient.User.Phone}\n" // already seen by this clinic
            + "رقم غلط,12345\n"        // invalid
            + ",01012345602\n";        // no name: invalid

        var (status, text) = await PostCsvAsync(ClinicAdmin, Preview, csv);

        Assert.Equal(200, status);
        Assert.Equal(["willBeAdded", "duplicateInFile", "alreadyInYourList", "invalid", "invalid"], States(text));
        var counts = Parse(text).GetProperty("counts");
        Assert.Equal(1, counts.GetProperty("willBeAdded").GetInt32());
        Assert.Equal(1, counts.GetProperty("duplicateInFile").GetInt32());
        Assert.Equal(1, counts.GetProperty("alreadyInYourList").GetInt32());
        Assert.Equal(2, counts.GetProperty("invalid").GetInt32());
        Assert.False(Parse(text).GetProperty("saved").GetBoolean());
        Assert.Equal(0, await RosterCountAsync());
    }

    // The privacy rule: whether a phone has a platform account must not show in the answer. Two files that differ only
    // in the phone (one has an account, one has none) answer identically once that phone is written the same.
    [Fact]
    public async Task A_phone_with_a_platform_account_answers_byte_for_byte_like_one_without()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);
        var elsewhere = await World.NewClinicAsync("Elsewhere");
        var otherDoctor = await World.NewDoctorAsync(elsewhere, "Dr Elsewhere");
        var account = await World.NewPatientAsync();
        await World.BookAsync(account, await SlotAsync(TimeSpan.FromHours(2), otherDoctor));
        const string free = "+201099990001";

        var (_, withAccount) = await PostCsvAsync(ClinicAdmin, Preview, $"name,phone\nنورا,{account.User!.Phone}\n");
        var (_, without) = await PostCsvAsync(ClinicAdmin, Preview, $"name,phone\nنورا,{free}\n");

        Assert.Equal(without, withAccount.Replace(account.User.Phone, free));
        Assert.Equal(["willBeAdded"], States(withAccount));
        Assert.DoesNotContain("account", withAccount, StringComparison.OrdinalIgnoreCase);

        // The same holds for the saved import, and the saved row is never linked to the account.
        var (_, savedWith) = await PostCsvAsync(ClinicAdmin, Commit, $"name,phone\nنورا,{account.User.Phone}\n");
        Assert.Equal(["willBeAdded"], States(savedWith));
        var row = await World.WithDbAsync(d => d.ClinicPatients.AsNoTracking().SingleAsync(r => r.ClinicId == Clinic.Id && r.Phone == account.User.Phone));
        Assert.Null(row.PatientUserId);
        Assert.Equal("نورا", row.DisplayName);
        Assert.Equal(ClinicPatientSource.Import, row.Source);
    }

    [Fact]
    public async Task The_commit_adds_the_rows_sends_nothing_and_writes_one_audit_row_without_names_or_numbers()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);
        var outboundBefore = await World.WithDbAsync(d => d.OutboundMessages.CountAsync());
        var smsBefore = Factory.Sms.Sent.Count;
        var pushBefore = Factory.Push.Sent.Count;

        var (status, text) = await PostCsvAsync(ClinicAdmin, Commit, "name,phone\nسارة المهدي,01012345611\nخالد,01012345612\nخالد,01012345612\n");

        Assert.Equal(200, status);
        Assert.True(Parse(text).GetProperty("saved").GetBoolean());
        Assert.Equal(["willBeAdded", "willBeAdded", "duplicateInFile"], States(text));
        Assert.Equal(2, await RosterCountAsync());
        Assert.Equal(outboundBefore, await World.WithDbAsync(d => d.OutboundMessages.CountAsync()));
        Assert.Equal(smsBefore, Factory.Sms.Sent.Count);
        Assert.Equal(pushBefore, Factory.Push.Sent.Count);

        var audit = await World.WithDbAsync(d => d.ClinicAuditLog.AsNoTracking()
            .Where(a => a.ClinicId == Clinic.Id && a.Action == "clinicPatient.imported").ToListAsync());
        var entry = Assert.Single(audit);
        Assert.Equal(ClinicAdmin.User!.Id, entry.ActorUserId);
        Assert.Equal(2, Parse(entry.AfterJson!).GetProperty("added").GetInt32());
        Assert.DoesNotContain("سارة", entry.AfterJson);
        Assert.DoesNotContain("01012345611", entry.AfterJson);
        Assert.DoesNotContain("1012345611", entry.AfterJson);

        // Saving the same file again adds nothing: every phone is already in the list.
        var (_, again) = await PostCsvAsync(ClinicAdmin, Commit, "name,phone\nسارة المهدي,01012345611\nخالد,01012345612\n");
        Assert.Equal(["alreadyInYourList", "alreadyInYourList"], States(again));
        Assert.Equal(2, await RosterCountAsync());
    }

    [Fact]
    public async Task Only_the_clinic_admin_imports_and_the_switch_off_refuses_everyone()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);
        foreach (var url in new[] { Preview, Commit })
        {
            Assert.Equal(403, (await PostCsvAsync(Staff, url, "name,phone\nأ,01012345621\n")).Status);
            Assert.Equal(403, (await PostCsvAsync(DoctorSession, url, "name,phone\nأ,01012345621\n")).Status);
        }

        Disable(FeatureKeys.PatientImport);
        Assert.Equal(403, (await PostCsvAsync(ClinicAdmin, Preview, "name,phone\nأ,01012345621\n")).Status);
        Assert.Equal(403, (await PostCsvAsync(ClinicAdmin, Commit, "name,phone\nأ,01012345621\n")).Status);
        Assert.Equal(0, await RosterCountAsync());
    }

    [Fact]
    public async Task Another_clinics_roster_does_not_make_a_phone_already_in_your_list()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);
        var clinicB = await World.NewClinicAsync("Clinic B");
        var adminB = await World.LoginAsync(await World.NewStaffAsync(clinicB, isAdmin: true));
        Assert.Equal(200, (await PostCsvAsync(adminB, Commit, "name,phone\nعميل,01012345631\n")).Status);

        var (_, text) = await PostCsvAsync(ClinicAdmin, Commit, "name,phone\nعميل,01012345631\n");

        Assert.Equal(["willBeAdded"], States(text));
        Assert.Equal(1, await RosterCountAsync());
        Assert.Equal(1, await RosterCountAsync(clinicB.Id));
    }

    [Fact]
    public async Task A_csv_with_a_BOM_a_semicolon_quotes_and_an_Arabic_header_is_read_with_the_leading_zero()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);
        var csv = "\uFEFFالاسم;رقم الموبايل\r\n\"أحمد، علي\";01012345641\r\n\r\n\"سلمى \"\"سوسو\"\"\";\"010 1234 5642\"\r\n";

        var (status, text) = await PostFileAsync(ClinicAdmin, Commit, Encoding.UTF8.GetBytes(csv), "p.csv");

        Assert.Equal(200, status);
        Assert.Equal(["willBeAdded", "willBeAdded"], States(text));
        var rows = await World.WithDbAsync(d => d.ClinicPatients.AsNoTracking().Where(r => r.ClinicId == Clinic.Id).OrderBy(r => r.Phone).ToListAsync());
        Assert.Equal(["+201012345641", "+201012345642"], rows.Select(r => r.Phone).ToArray());
        Assert.Equal(["أحمد، علي", "سلمى \"سوسو\""], rows.Select(r => r.DisplayName).ToArray());
    }

    [Fact]
    public async Task A_file_over_two_megabytes_or_two_thousand_rows_or_with_no_file_is_refused()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);
        var many = new StringBuilder("name,phone\n");
        for (var i = 0; i < 2001; i++)
        {
            many.Append("اسم,0101").Append((2000000 + i).ToString("D7")).Append('\n');
        }

        Assert.Equal(400, (await PostCsvAsync(ClinicAdmin, Preview, many.ToString())).Status);
        Assert.Equal(400, (await PostFileAsync(ClinicAdmin, Preview, new byte[(2 * 1024 * 1024) + 1], "big.csv")).Status);
        Assert.Equal(400, (await PostFileAsync(ClinicAdmin, Preview, [], "empty.csv")).Status);
        Assert.Equal(400, (await PostFileAsync(ClinicAdmin, Preview, [0xD0, 0xCF, 0x11, 0xE0, 0, 0], "old.xls")).Status);
        Assert.Equal(400, (await PostFileAsync(ClinicAdmin, Preview, [0x50, 0x4B, 0x03, 0x04, 1, 2, 3], "broken.xlsx")).Status);
        Assert.Equal(0, await RosterCountAsync());

        var edge = new StringBuilder("name,phone\n");
        for (var i = 0; i < 2000; i++)
        {
            edge.Append("اسم,0101").Append((3000000 + i).ToString("D7")).Append('\n');
        }

        Assert.Equal(200, (await PostCsvAsync(ClinicAdmin, Preview, edge.ToString())).Status);
    }

    private static byte[] WorkbookWith(Cell[][] rows)
    {
        using var stream = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook))
        {
            var workbook = document.AddWorkbookPart();
            workbook.Workbook = new Workbook(new Sheets());
            AddSheet(workbook, 1, "First", rows);
        }

        return stream.ToArray();
    }

    private static byte[] Workbook()
    {
        using var stream = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook))
        {
            var workbook = document.AddWorkbookPart();
            workbook.Workbook = new Workbook(new Sheets());
            AddSheet(workbook, 1, "First",
            [
                [Text("الاسم"), Text("الموبايل")],
                [Text("ليلى"), Number("1012345651")],         // Excel dropped the leading zero
                [Text("هدى"), Text("01012345652")],
                [Text("فورميولا"), Formula("=\"01012345653\"")], // a formula is not evaluated: the phone is empty
            ]);
            AddSheet(workbook, 2, "Second", [[Text("ثاني"), Text("01012345659")]]);
        }

        return stream.ToArray();
    }

    private static Cell Text(string s) => new() { DataType = CellValues.InlineString, InlineString = new InlineString(new Text(s)) };

    private static Cell Number(string s) => new() { CellValue = new CellValue(s) };

    private static Cell Formula(string f) => new() { CellFormula = new CellFormula(f.TrimStart('=')), CellValue = new CellValue("01012345653") };

    private static void AddSheet(WorkbookPart workbook, uint id, string name, Cell[][] rows)
    {
        var part = workbook.AddNewPart<WorksheetPart>();
        var data = new SheetData();
        foreach (var cells in rows)
        {
            data.Append(new Row(cells.Select(c => (OpenXmlElement)c)));
        }

        part.Worksheet = new Worksheet(data);
        workbook.Workbook.Sheets!.Append(new Sheet { Id = workbook.GetIdOfPart(part), SheetId = id, Name = name });
    }

    [Fact]
    public async Task An_xlsx_reads_the_first_sheet_only_as_text_and_never_evaluates_a_formula()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);

        var (status, text) = await PostFileAsync(ClinicAdmin, Commit, Workbook(), "patients.xlsx");

        Assert.Equal(200, status);
        Assert.Equal(["willBeAdded", "willBeAdded", "invalid"], States(text));
        var phones = await World.WithDbAsync(d => d.ClinicPatients.AsNoTracking().Where(r => r.ClinicId == Clinic.Id).OrderBy(r => r.Phone).Select(r => r.Phone).ToListAsync());
        Assert.Equal(["+201012345651", "+201012345652"], phones);
    }

    // A second clash on the same phone (here forced with a trigger) must answer a clear, retryable 409, never a 500.
    [Fact]
    public async Task A_conflict_that_repeats_answers_409_retry_not_500()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);
        await World.WithDbAsync(d => d.Database.ExecuteSqlRawAsync(
            "CREATE OR REPLACE FUNCTION f6_force_clash() RETURNS trigger AS $$ BEGIN "
            + "IF NEW.phone = '+201012345677' THEN RAISE EXCEPTION 'clash' USING ERRCODE = '23505', CONSTRAINT = 'ux_clinic_patients_clinic_phone'; END IF; RETURN NEW; END $$ LANGUAGE plpgsql; "
            + "DROP TRIGGER IF EXISTS f6_force_clash ON clinic_patients; "
            + "CREATE TRIGGER f6_force_clash BEFORE INSERT ON clinic_patients FOR EACH ROW EXECUTE FUNCTION f6_force_clash();"));
        try
        {
            var (status, text) = await PostCsvAsync(ClinicAdmin, Commit, "name,phone\nمنى,01012345677\n");

            Assert.Equal(409, status);
            Assert.Contains("PATIENT_IMPORT_RETRY", text);
            Assert.Equal(0, await RosterCountAsync());
        }
        finally
        {
            await World.WithDbAsync(d => d.Database.ExecuteSqlRawAsync("DROP TRIGGER IF EXISTS f6_force_clash ON clinic_patients; DROP FUNCTION IF EXISTS f6_force_clash();"));
        }
    }

    // B9 (Dec 23, 2026): a phone written with Arabic-Indic or Persian digits is the same number, in the import and in
    // every other endpoint that takes a phone, because the fold happens in PhoneNumber.Clean.
    [Fact]
    public async Task Arabic_and_Persian_digits_are_read_as_the_same_phone()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);

        Assert.True(PhoneNumber.TryNormalize("٠١٠١٢٣٤٥٦٧٨", out var arabic));
        Assert.Equal("+201012345678", arabic);
        Assert.True(PhoneNumber.TryNormalize("۰۱۰۱۲۳۴۵۶۷۸", out var persian));
        Assert.Equal("+201012345678", persian);
        Assert.True(PhoneNumber.TryNormalize("+٢٠١٠١٢٣٤٥٦٧٨", out var withPrefix));
        Assert.Equal("+201012345678", withPrefix);

        var (status, text) = await PostCsvAsync(ClinicAdmin, Preview, "name,phone\nمنى,٠١٠١٢٣٤٥٦٧٨\nسارة,۰۱۰۱۲۳۴۵۶۷۹\n");

        Assert.Equal(200, status);
        Assert.Equal(["willBeAdded", "willBeAdded"], States(text));
        var phones = Parse(text).GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("phone").GetString()).ToArray();
        Assert.Equal(["+201012345678", "+201012345679"], phones);
    }

    // An invalid row now says which cell failed, so the desk fixes that one instead of reading the line again (B9).
    [Fact]
    public async Task An_invalid_row_says_which_cell_is_wrong()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);

        var (status, text) = await PostCsvAsync(ClinicAdmin, Preview, "name,phone\n,01012345688\nمنى,12345\n,12345\nمنى,01012345689\n");

        Assert.Equal(200, status);
        Assert.Equal(["invalid", "invalid", "invalid", "willBeAdded"], States(text));
        var reasons = Parse(text).GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("reason").GetString()).ToArray();
        Assert.Equal(["invalidName", "invalidPhone", "invalidName", null], reasons);
    }

    // B11: a file that cannot be read at all answers its own code, so the dashboard shows an MSA message instead of the
    // API's English one. The invalid bytes below are not UTF-8 and are not a workbook either.
    [Fact]
    public async Task A_file_that_cannot_be_read_answers_its_own_code()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);

        var (status, text) = await PostFileAsync(ClinicAdmin, Preview, [0xC3, 0x28, 0xA0, 0xA1, 0xFF, 0xFE], "patients.csv");

        Assert.Equal(400, status);
        Assert.Equal("PATIENT_IMPORT_FILE_UNREADABLE", Parse(text).GetProperty("code").GetString());
        Assert.Equal(0, await RosterCountAsync());
    }

    // B26: a PDF renamed to .csv is not a patient list. Its bytes decode as text, so it used to come back as a page of
    // invalid rows with a 200; it is now refused by its own signature before a single row is read.
    [Fact]
    public async Task A_pdf_named_csv_is_refused_as_not_a_list()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);

        var pdf = Encoding.UTF8.GetBytes("%PDF-1.7\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<<>>\n%%EOF\n");
        var (status, text) = await PostFileAsync(ClinicAdmin, Preview, pdf, "patients.csv");

        Assert.Equal(400, status);
        Assert.Equal("PATIENT_IMPORT_FILE_UNREADABLE", Parse(text).GetProperty("code").GetString());
        Assert.Equal(0, await RosterCountAsync());
    }

    // D6: a file with nothing under its header, or only blank lines, is not a list. It used to come back as an empty
    // preview, and the final import answered saved:true and wrote an audit row for nothing.
    [Fact]
    public async Task A_file_with_no_patient_rows_is_refused_on_the_preview_and_on_the_import()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);

        var headerOnlyWorkbook = WorkbookWith([[Text("الاسم"), Text("الموبايل")]]);
        var blankWorkbook = WorkbookWith([]);

        (byte[] Bytes, string Name)[] cases =
        [
            (blankWorkbook, "blank.xlsx"),
            (headerOnlyWorkbook, "header.xlsx"),
            (Encoding.UTF8.GetBytes("name,phone\n"), "header.csv"),
            (Encoding.UTF8.GetBytes("\n\n   \n\n"), "blank.csv"),
        ];

        foreach (var (bytes, name) in cases)
        {
            var (status, text) = await PostFileAsync(ClinicAdmin, Preview, bytes, name);
            Assert.Equal(400, status);
            Assert.Equal("PATIENT_IMPORT_FILE_EMPTY", Parse(text).GetProperty("code").GetString());
        }

        // The import refuses the same file and writes nothing: no patient and no audit row.
        var (commitStatus, commitText) = await PostFileAsync(ClinicAdmin, Commit, headerOnlyWorkbook, "header.xlsx");
        Assert.Equal(400, commitStatus);
        Assert.Equal("PATIENT_IMPORT_FILE_EMPTY", Parse(commitText).GetProperty("code").GetString());
        Assert.Equal(0, await RosterCountAsync());
        Assert.Equal(0, await World.WithDbAsync(d => d.ClinicAuditLog
            .CountAsync(a => a.ClinicId == Clinic.Id && a.Action == "clinicPatient.imported")));
    }

    // The refusal is about a file with no rows, not about bad rows: a list whose rows are all invalid still previews.
    [Fact]
    public async Task A_file_whose_rows_are_all_invalid_still_shows_the_preview()
    {
        Enable(FeatureKeys.PatientRecords, FeatureKeys.PatientImport);

        var (status, text) = await PostCsvAsync(ClinicAdmin, Preview, "name,phone\nليلى,\n");

        Assert.Equal(200, status);
        Assert.Equal(["invalid"], States(text));
        Assert.Equal(0, await RosterCountAsync());
    }
}
