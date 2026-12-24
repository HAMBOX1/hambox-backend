using System.Text;
using ClosedXML.Excel;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Catalog.Infrastructure.Packaging;

/// <summary>Excel (.xlsx) and CSV reading / writing for the filter sheets.</summary>
internal sealed class FilterSheetCodec : IFilterSheetCodec
{
    private const int MaxRows = 50_000;
    private const int MaxColumns = 200;

    public FilterSheet Read(Stream stream, string fileName)
    {
        var name = fileName.ToLowerInvariant();
        if (name.EndsWith(".xlsx", StringComparison.Ordinal))
        {
            return ReadExcel(stream);
        }

        if (name.EndsWith(".csv", StringComparison.Ordinal) || name.EndsWith(".txt", StringComparison.Ordinal))
        {
            return ReadCsv(stream);
        }

        throw new InvalidDataException(Say("Upload an .xlsx or .csv file.", "ارفع ملف .xlsx أو .csv."));
    }

    public byte[] Write(FilterSheet sheet, string format, string sheetName = "Filters") =>
        string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase) ? WriteCsv(sheet) : WriteExcel(sheet, sheetName);

    private static FilterSheet ReadExcel(Stream stream)
    {
        try
        {
            using var workbook = new XLWorkbook(stream);
            var worksheet = workbook.Worksheets.First();
            var used = worksheet.RangeUsed();
            if (used is null)
            {
                return new FilterSheet([], []);
            }

            var columns = used.LastColumn().ColumnNumber();
            CheckSize(used.RowCount(), columns);
            var firstRow = used.FirstRow().RowNumber();
            var header = Enumerable.Range(1, columns).Select(c => worksheet.Cell(firstRow, c).GetString().Trim()).ToList();
            var rows = new List<IReadOnlyList<string>>();
            var numbers = new List<int>();
            for (var r = firstRow + 1; r <= used.LastRow().RowNumber(); r++)
            {
                var cells = Enumerable.Range(1, columns).Select(c => worksheet.Cell(r, c).GetString().Trim()).ToList();
                if (cells.Any(c => c.Length > 0))
                {
                    rows.Add(cells);
                    numbers.Add(r);
                }
            }

            return new FilterSheet(header, rows, numbers);
        }
        catch (Exception ex) when (ex is not InvalidDataException)
        {
            throw new InvalidDataException(Say("The Excel file could not be read.", "تعذّرت قراءة ملف Excel."), ex);
        }
    }

    private static FilterSheet ReadCsv(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();
        var records = ParseCsv(text);
        if (records.Count == 0)
        {
            return new FilterSheet([], []);
        }

        CheckSize(records.Count, records[0].Count);
        var header = records[0].Select(c => c.Trim()).ToList();
        var filled = records.Select((Cells, Index) => (Cells, Number: Index + 1)).Skip(1).Where(r => r.Cells.Any(c => c.Trim().Length > 0)).ToList();
        var rows = filled
            .Select(r => (IReadOnlyList<string>)Enumerable.Range(0, header.Count).Select(i => i < r.Cells.Count ? Unescape(r.Cells[i].Trim()) : string.Empty).ToList())
            .ToList();
        return new FilterSheet(header, rows, filled.Select(r => r.Number).ToList());
    }

    /// <summary>A sheet that is too big is refused: reading a part of it would pass for the whole.</summary>
    private static void CheckSize(int rows, int columns)
    {
        if (rows - 1 > MaxRows || columns > MaxColumns)
        {
            throw new InvalidDataException(Say($"The sheet is too big: at most {MaxRows:N0} rows and {MaxColumns} columns. Split it into smaller files.", $"الشيت أكبر من المسموح: {MaxRows:N0} صف و{MaxColumns} عمود على الأكثر. قسّمه إلى ملفات أصغر."));
        }
    }

    /// <summary>RFC 4180 style CSV: quoted cells, doubled quotes, commas or semicolons, CRLF or LF.</summary>
    internal static List<List<string>> ParseCsv(string text)
    {
        var records = new List<List<string>>();
        var first = text.Split('\n', 2)[0];
        var delimiter = first.Count(c => c == ';') > first.Count(c => c == ',') ? ';' : ',';
        var row = new List<string>();
        var cell = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inQuotes)
            {
                if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    cell.Append('"');
                    i++;
                }
                else if (ch == '"')
                {
                    inQuotes = false;
                }
                else
                {
                    cell.Append(ch);
                }

                continue;
            }

            if (ch == '"')
            {
                inQuotes = true;
            }
            else if (ch == delimiter)
            {
                row.Add(cell.ToString());
                cell.Clear();
            }
            else if (ch == '\n' || ch == '\r')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                row.Add(cell.ToString());
                cell.Clear();
                records.Add(row);
                row = [];
            }
            else
            {
                cell.Append(ch);
            }
        }

        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            records.Add(row);
        }

        return records;
    }

    private static byte[] WriteExcel(FilterSheet sheet, string sheetName)
    {
        using var workbook = new XLWorkbook();
        var worksheet = workbook.Worksheets.Add(sheetName);
        for (var c = 0; c < sheet.Header.Count; c++)
        {
            var cell = worksheet.Cell(1, c + 1);
            cell.Value = sheet.Header[c];
            cell.Style.Font.Bold = true;
        }

        for (var r = 0; r < sheet.Rows.Count; r++)
        {
            for (var c = 0; c < sheet.Rows[r].Count; c++)
            {
                // Everything is text, so ids and codes are never turned into numbers or dates by Excel.
                worksheet.Cell(r + 2, c + 1).SetValue(sheet.Rows[r][c]);
                worksheet.Cell(r + 2, c + 1).Style.NumberFormat.Format = "@";
            }
        }

        worksheet.SheetView.FreezeRows(1);
        worksheet.Columns().AdjustToContents(1, Math.Min(sheet.Rows.Count + 1, 200));
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static byte[] WriteCsv(FilterSheet sheet)
    {
        var builder = new StringBuilder();
        builder.Append('﻿');
        builder.AppendLine(string.Join(',', sheet.Header.Select(Escape)));
        foreach (var row in sheet.Rows)
        {
            builder.AppendLine(string.Join(',', row.Select(Escape)));
        }

        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    /// <summary>Takes off the quote mark <see cref="Escape"/> puts before a formula sign.</summary>
    private static string Unescape(string value) => value is ['\'', '=' or '+' or '@' or '\'', ..] ? value[1..] : value;

    private static string Escape(string value)
    {
        // A cell starting with = + - @ would be run as a formula when the CSV is opened in Excel; prefix it with a quote mark.
        // A text that already starts with one gets another, so that reading it back never takes away its own.
        if (value.Length > 0 && (value[0] is '=' or '+' or '@' || value is ['\'', '=' or '+' or '@' or '\'', ..]))
        {
            value = "'" + value;
        }

        return value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }
}
