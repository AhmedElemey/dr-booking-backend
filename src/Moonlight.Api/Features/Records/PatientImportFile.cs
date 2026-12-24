using System.IO.Compression;
using System.Text;

using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

using Moonlight.Api.Common;

namespace Moonlight.Api.Features.Records;

/// <summary>One data row of an uploaded patient list, as text: nothing is interpreted here.</summary>
public sealed record ImportRow(int Row, string Name, string Phone);

/// <summary>
/// Reads a patient list from a CSV or an .xlsx file into plain text rows. Every value is read as text, so a leading 0 in a
/// phone survives; a formula cell is never evaluated and counts as empty; only the first sheet of a workbook is read; and
/// a file over 2 MB or 2,000 rows is refused before anything is looked at.
/// </summary>
public static class PatientImportFile
{
    public const int MaxBytes = 2 * 1024 * 1024;
    public const int MaxRows = 2000;

    // What a workbook may unpack to, so a small zip cannot become a huge one in memory.
    private const long MaxUnpackedBytes = 30L * 1024 * 1024;
    private const int MaxEntries = 200;

    private static readonly HashSet<string> NameHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "name", "full name", "fullname", "patient", "patient name", "الاسم", "اسم", "الاسم بالكامل", "اسم المريض", "المريض",
    };

    private static readonly HashSet<string> PhoneHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "phone", "phone number", "mobile", "mobile number", "tel", "telephone", "الرقم", "رقم", "التليفون", "الموبايل",
        "رقم الموبايل", "رقم التليفون", "الهاتف", "رقم الهاتف", "موبايل", "تليفون",
    };

    public static async Task<List<ImportRow>> ReadAsync(IFormFile? file, CancellationToken ct)
    {
        if (file is null || file.Length == 0)
        {
            throw ApiException.Validation("file", "file is required.");
        }

        if (file.Length > MaxBytes)
        {
            throw ApiException.Validation("file", "file is larger than 2 MB.");
        }

        byte[] bytes;
        await using (var input = file.OpenReadStream())
        {
            using var buffer = new MemoryStream();
            await input.CopyToAsync(buffer, ct);
            bytes = buffer.ToArray();
        }

        // A PDF renamed to .csv is not a list: its bytes decode as text, so it used to come back as a page of invalid
        // rows and a 200. The signature is checked before anything is read (B26, Dec 24, 2026).
        if (LooksLikePdf(bytes))
        {
            throw new ApiException(ErrorCodes.PatientImportFileUnreadable);
        }

        List<string[]> cells;
        if (bytes.Length >= 4 && bytes[0] == 0x50 && bytes[1] == 0x4B)
        {
            cells = ReadWorkbook(bytes);
        }
        else if (bytes.Length >= 4 && bytes[0] == 0xD0 && bytes[1] == 0xCF && bytes[2] == 0x11 && bytes[3] == 0xE0)
        {
            throw ApiException.Validation("file", "an old .xls file is not supported: save it as .xlsx or .csv.");
        }
        else
        {
            cells = ReadCsv(bytes);
        }

        var rows = ToRows(cells);

        // A header with nothing under it, or a file of blank lines, is not a list: it used to come back as an empty
        // preview, and the final import answered saved:true and wrote an audit row for nothing (D6, Dec 24, 2026).
        if (rows.Count == 0)
        {
            throw new ApiException(ErrorCodes.PatientImportFileEmpty);
        }

        return rows;
    }

    private static bool LooksLikePdf(byte[] bytes) =>
        bytes.Length >= 5
        && bytes[0] == (byte)'%'
        && bytes[1] == (byte)'P'
        && bytes[2] == (byte)'D'
        && bytes[3] == (byte)'F'
        && bytes[4] == (byte)'-';

    // The header row, when there is one, says which column is which; without one the first column is the name and the
    // second is the phone.
    private static List<ImportRow> ToRows(List<string[]> lines)
    {
        var nameColumn = 0;
        var phoneColumn = 1;
        var start = 0;
        if (lines.Count > 0)
        {
            var header = lines[0];
            var n = Array.FindIndex(header, c => NameHeaders.Contains(c.Trim()));
            var p = Array.FindIndex(header, c => PhoneHeaders.Contains(c.Trim()));
            if (n >= 0 || p >= 0)
            {
                start = 1;
                nameColumn = n >= 0 ? n : (p == 0 ? 1 : 0);
                phoneColumn = p >= 0 ? p : (n == 1 ? 0 : 1);
            }
        }

        var rows = new List<ImportRow>();
        for (var i = start; i < lines.Count; i++)
        {
            var line = lines[i];
            // A blank line in the middle of a list is not a patient: it is skipped rather than counted as an invalid row,
            // so a file of blank lines ends up with no rows at all and is refused as empty.
            if (line.All(string.IsNullOrWhiteSpace))
            {
                continue;
            }

            rows.Add(new ImportRow(
                i + 1,
                nameColumn < line.Length ? line[nameColumn].Trim() : "",
                phoneColumn < line.Length ? line[phoneColumn].Trim() : ""));
            if (rows.Count > MaxRows)
            {
                throw ApiException.Validation("file", "the file has more than 2,000 rows.");
            }
        }

        return rows;
    }

    // ---- CSV -----------------------------------------------------------------------------------------------------

    private static List<string[]> ReadCsv(byte[] bytes)
    {
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new ApiException(ErrorCodes.PatientImportFileUnreadable);
        }

        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        var firstLineEnd = text.IndexOfAny(['\r', '\n']);
        var firstLine = firstLineEnd < 0 ? text : text[..firstLineEnd];
        var delimiter = ',';
        var best = firstLine.Count(c => c == ',');
        foreach (var candidate in new[] { ';', '\t' })
        {
            var count = firstLine.Count(c => c == candidate);
            if (count > best)
            {
                best = count;
                delimiter = candidate;
            }
        }

        var lines = new List<string[]>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    field.Append(c);
                }

                continue;
            }

            if (c == '"' && field.Length == 0)
            {
                quoted = true;
            }
            else if (c == delimiter)
            {
                fields.Add(field.ToString());
                field.Clear();
            }
            else if (c == '\r' || c == '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                EndLine(lines, fields, field);
            }
            else
            {
                field.Append(c);
            }

            if (lines.Count > MaxRows + 1)
            {
                throw ApiException.Validation("file", "the file has more than 2,000 rows.");
            }
        }

        EndLine(lines, fields, field);
        return lines;
    }

    // A line with nothing in it is skipped; its number is kept out of the count so row numbers match what a person sees.
    private static void EndLine(List<string[]> lines, List<string> fields, StringBuilder field)
    {
        fields.Add(field.ToString());
        field.Clear();
        if (fields.Any(f => f.Trim().Length > 0))
        {
            lines.Add([.. fields]);
        }

        fields.Clear();
    }

    // ---- xlsx ----------------------------------------------------------------------------------------------------

    private static List<string[]> ReadWorkbook(byte[] bytes)
    {
        try
        {
            using (var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read))
            {
                if (zip.Entries.Count > MaxEntries || zip.Entries.Sum(e => e.Length) > MaxUnpackedBytes)
                {
                    throw ApiException.Validation("file", "the workbook is too large.");
                }
            }

            using var document = SpreadsheetDocument.Open(new MemoryStream(bytes), false);
            var workbook = document.WorkbookPart ?? throw ApiException.Validation("file", "the workbook is empty.");
            var firstSheet = workbook.Workbook.Sheets?.Elements<Sheet>().FirstOrDefault()
                ?? throw ApiException.Validation("file", "the workbook is empty.");
            if (firstSheet.Id?.Value is not { } id || workbook.GetPartById(id) is not WorksheetPart sheetPart)
            {
                throw ApiException.Validation("file", "the workbook is empty.");
            }

            var shared = workbook.SharedStringTablePart?.SharedStringTable?.Elements<SharedStringItem>().Select(i => i.InnerText).ToList() ?? [];
            var lines = new List<string[]>();
            foreach (var row in sheetPart.Worksheet.Descendants<Row>())
            {
                var values = new Dictionary<int, string>();
                var maxColumn = -1;
                var position = 0;
                foreach (var cell in row.Elements<Cell>())
                {
                    var column = cell.CellReference?.Value is { } reference ? ColumnIndex(reference) : position;
                    position = column + 1;
                    var text = CellText(cell, shared);
                    if (text.Length > 0 && column < 50)
                    {
                        values[column] = text;
                        maxColumn = Math.Max(maxColumn, column);
                    }
                }

                if (maxColumn < 0)
                {
                    continue;
                }

                var line = new string[maxColumn + 1];
                for (var i = 0; i <= maxColumn; i++)
                {
                    line[i] = values.GetValueOrDefault(i, "");
                }

                lines.Add(line);
                if (lines.Count > MaxRows + 1)
                {
                    throw ApiException.Validation("file", "the file has more than 2,000 rows.");
                }
            }

            return lines;
        }
        catch (Exception ex) when (ex is InvalidDataException or OpenXmlPackageException or System.Xml.XmlException or FileFormatException or InvalidOperationException)
        {
            throw new ApiException(ErrorCodes.PatientImportFileUnreadable);
        }
    }

    // A cell's own stored text. A formula is not evaluated and its cached result is ignored, so what is read is only what
    // a person typed.
    private static string CellText(Cell cell, List<string> shared)
    {
        if (cell.CellFormula is not null)
        {
            return "";
        }

        var type = cell.DataType?.Value;
        if (type == CellValues.InlineString)
        {
            return cell.InlineString?.InnerText ?? "";
        }

        var raw = cell.CellValue?.Text ?? "";
        if (type == CellValues.SharedString)
        {
            return int.TryParse(raw, out var index) && index >= 0 && index < shared.Count ? shared[index] : "";
        }

        return type == CellValues.Boolean || type == CellValues.Error ? "" : raw;
    }

    private static int ColumnIndex(string reference)
    {
        var index = 0;
        foreach (var c in reference)
        {
            if (!char.IsLetter(c))
            {
                break;
            }

            index = (index * 26) + (char.ToUpperInvariant(c) - 'A' + 1);
        }

        return index - 1;
    }
}
