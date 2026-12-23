using System.Globalization;
using ClosedXML.Excel;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.ImportExport;
using HAMBOX.Modules.Catalog.Domain.Enums;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Catalog.Infrastructure.Packaging;

/// <summary>
/// Parses an uploaded file into the shared <see cref="ParsedCatalogPackage"/> shape.
/// <c>.hambox</c> delegates to <see cref="IHamboxPackageReader"/>. <c>.csv</c> always describes
/// exactly one <see cref="CatalogImportEntityType"/>. <c>.xlsx</c> is read by sheet name (case-
/// insensitive, matching <see cref="CatalogImportTemplateGenerator"/>'s sheet names) rather than
/// always the first sheet — this is what lets the <see cref="CatalogImportEntityType.Products"/>
/// template be one workbook with five tabs (Products/Variant Groups/Variant Options/Variants/
/// Inventory Codes) instead of five separate files, while an old single-sheet "Products" export
/// (sheet name "Products", no other tabs) still parses exactly as it did before — the extra sheets
/// are optional and default to empty lists when absent. Rows are read by column header name
/// (case-insensitive) so column order in a hand-edited template never matters.
/// </summary>
internal sealed class CatalogImportParser(IHamboxPackageReader hamboxReader) : ICatalogImportParser
{
    public async Task<ParsedCatalogPackage> ParseAsync(
        Stream fileStream,
        CatalogPackageFormat format,
        CatalogImportEntityType entityType,
        string? packagePassword,
        CancellationToken cancellationToken)
    {
        if (format == CatalogPackageFormat.Hambox)
        {
            return await hamboxReader.ReadAsync(fileStream, packagePassword, cancellationToken);
        }

        if (format == CatalogPackageFormat.Csv)
        {
            var csvRows = ReadCsvRows(fileStream);
            return ToPackage(entityType, csvRows, [], [], [], []);
        }

        using var workbook = new XLWorkbook(fileStream);

        if (entityType == CatalogImportEntityType.Products)
        {
            var primaryRows = ReadProductRows(workbook);
            if (ClientSheets.IsProductSheet(primaryRows))
            {
                return MergeClientExtras(
                    ToPackage(entityType, primaryRows, [], [], [], []),
                    ReadSheetRows(FindSheet(workbook, "Variant Groups")),
                    ReadSheetRows(FindSheet(workbook, "Variant Options")));
            }

            // Variants and Inventory Codes are deliberately not read here even if present in an
            // older-style workbook — variants are generated afterward via "Generate Variants",
            // and codes are added per-variant in the catalog admin UI, not bundled with a product import.
            return ToPackage(
                entityType,
                primaryRows,
                ReadSheetRows(FindSheet(workbook, "Variant Groups")),
                ReadSheetRows(FindSheet(workbook, "Variant Options")),
                [],
                []);
        }

        if (entityType == CatalogImportEntityType.Categories)
        {
            return ToPackage(entityType, ReadCategoryRows(workbook), [], [], [], []);
        }

        var sheet = FindSheet(workbook, entityType.ToString())
            ?? (entityType == CatalogImportEntityType.Codes ? FindSheet(workbook, "Stock") : null)
            ?? (entityType == CatalogImportEntityType.Collections ? FindSheet(workbook, ClientSheetsWriter.InternalCategoriesSheet) : null)
            ?? (entityType == CatalogImportEntityType.FilterLists ? FindSheet(workbook, ClientSheetsWriter.FilterListsSheet) : null)
            ?? workbook.Worksheets.FirstOrDefault();
        // The Pricing sheet has a banner row above its headers, so its header row is found by the SKU column.
        return ToPackage(entityType, ReadSheetRows(sheet, entityType == CatalogImportEntityType.Pricing ? "SKU" : null), [], [], [], []);
    }

    private static ParsedCatalogPackage ToPackage(
        CatalogImportEntityType entityType,
        List<Dictionary<string, string>> primaryRows,
        List<Dictionary<string, string>> optionGroupRows,
        List<Dictionary<string, string>> optionRows,
        List<Dictionary<string, string>> variantRows,
        List<Dictionary<string, string>> codeRows) => Rows(entityType, primaryRows, optionGroupRows, optionRows, variantRows, codeRows) with
    {
        Warnings = ClientSheets.UnusedColumns(entityType, primaryRows),
    };

    private static ParsedCatalogPackage Rows(
        CatalogImportEntityType entityType,
        List<Dictionary<string, string>> primaryRows,
        List<Dictionary<string, string>> optionGroupRows,
        List<Dictionary<string, string>> optionRows,
        List<Dictionary<string, string>> variantRows,
        List<Dictionary<string, string>> codeRows) => entityType switch
    {
        CatalogImportEntityType.Categories => ParsedCatalogPackage.Empty with
        {
            Categories = ClientSheets.IsCategorySheet(primaryRows)
                ? ClientSheets.Categories(primaryRows).Categories
                : primaryRows.Select((r, i) => ToCategoryRow(r, i)).ToList(),
            Collections = ClientSheets.IsCategorySheet(primaryRows) ? ClientSheets.Categories(primaryRows).Collections : [],
        },
        CatalogImportEntityType.Pricing => ParsedCatalogPackage.Empty with { Prices = ClientSheets.Pricing(primaryRows) },
        CatalogImportEntityType.FilterLists => ParsedCatalogPackage.Empty with { FilterLists = ClientSheets.FilterLists(primaryRows) },
        CatalogImportEntityType.Collections => ParsedCatalogPackage.Empty with { Collections = primaryRows.Select((r, i) => ToCollectionRow(r, i)).ToList() },
        CatalogImportEntityType.Products when ClientSheets.IsProductSheet(primaryRows) => ClientProducts(primaryRows),
        CatalogImportEntityType.Products => ParsedCatalogPackage.Empty with
        {
            Products = primaryRows.Select((r, i) => ToProductRow(r, i)).ToList(),
            OptionGroups = optionGroupRows.Select((r, i) => ToOptionGroupRow(r, i)).ToList(),
            Options = optionRows.Select((r, i) => ToOptionRow(r, i)).ToList(),
            Variants = variantRows.Select((r, i) => ToVariantRow(r, i)).ToList(),
            Codes = codeRows.Select((r, i) => ToCodeRow(r, i)).ToList(),
        },
        CatalogImportEntityType.Inventory => ParsedCatalogPackage.Empty with { Variants = primaryRows.Select((r, i) => ToVariantRow(r, i)).ToList() },
        CatalogImportEntityType.Codes => ParsedCatalogPackage.Empty with
        {
            Codes = ClientSheets.IsStockSheet(primaryRows)
                ? ClientSheets.Stock(primaryRows)
                : primaryRows.Select((r, i) => ToCodeRow(r, i)).ToList(),
        },
        _ => throw new InvalidDataException($"'{entityType}' uploads must specify a single entity type."),
    };

    private static ParsedCatalogPackage ClientProducts(List<Dictionary<string, string>> rows)
    {
        var (products, groups, options, variants) = ClientSheets.Products(rows);
        return ParsedCatalogPackage.Empty with { Products = products, OptionGroups = groups, Options = options, Variants = variants };
    }

    private static ParsedCatalogPackage MergeClientExtras(
        ParsedCatalogPackage package,
        List<Dictionary<string, string>> groupRows,
        List<Dictionary<string, string>> optionRows)
    {
        var groups = groupRows.Select((r, i) => ToOptionGroupRow(r, i)).ToList();
        var options = optionRows.Select((r, i) => ToOptionRow(r, i)).ToList();
        var groupKeys = groups.Select(g => (g.ProductImportKey.ToUpperInvariant(), g.Key.ToUpperInvariant())).ToHashSet();
        groups.AddRange(package.OptionGroups
            .Where(g => !groupKeys.Contains((g.ProductImportKey.ToUpperInvariant(), g.Key.ToUpperInvariant()))));

        var optionKeys = options.Select(o => (o.ProductImportKey.ToUpperInvariant(), o.GroupKey.ToUpperInvariant(), o.Value.ToUpperInvariant())).ToHashSet();
        options.AddRange(package.Options
            .Where(o => !optionKeys.Contains((o.ProductImportKey.ToUpperInvariant(), o.GroupKey.ToUpperInvariant(), o.Value.ToUpperInvariant()))));

        return package with { OptionGroups = groups, Options = options };
    }

    // ---------- tabular readers ----------

    // Tabs that mean something other than "a category's products" — everything else in a Products workbook is read as
    // a category tab (see ReadProductRows). The names match CatalogImportTemplateGenerator plus the usual notes tabs.
    private static readonly HashSet<string> NonCategorySheets = CatalogSheetNames.Reserved;

    /// <summary>
    /// The product rows of a Products workbook. Besides the classic "Products" tab, any other tab that is not one of the
    /// reserved names is a category tab: its name is the category, so a row there does not need a CategorySlug cell
    /// (a filled one still wins). A workbook with only a "Products" tab, or a single tab of any name, reads exactly as
    /// before. The rows are merged into one list so row numbers stay unique across tabs.
    /// </summary>
    private static List<Dictionary<string, string>> ReadProductRows(XLWorkbook workbook)
    {
        var productsSheet = FindSheet(workbook, "Products");
        if (productsSheet is null && workbook.Worksheets.Count <= 1)
        {
            return ReadSheetRows(workbook.Worksheets.FirstOrDefault());
        }

        var rows = ReadSheetRows(productsSheet);
        var tabs = workbook.Worksheets.Where(s => !NonCategorySheets.Contains(s.Name.Trim())).ToList();
        foreach (var sheet in tabs)
        {
            var category = sheet.Name.Trim();
            foreach (var row in ReadSheetRows(sheet))
            {
                if (string.IsNullOrWhiteSpace(Get(row, "CategorySlug")))
                {
                    row["CategorySlug"] = category;
                }

                rows.Add(row);
            }
        }

        return Renumbered(rows, tabs.Count > 0);
    }

    /// <summary>
    /// The category rows of a Categories workbook: the "Categories" tab, plus one tab per parent category (the tab name is the
    /// parent), so a row there does not need a ParentSlug cell (a filled one still wins). A workbook with only a "Categories"
    /// tab, or a single tab of any name, reads exactly as before.
    /// </summary>
    private static List<Dictionary<string, string>> ReadCategoryRows(XLWorkbook workbook)
    {
        var primary = FindSheet(workbook, "Categories");
        if (primary is null && workbook.Worksheets.Count <= 1)
        {
            return ReadSheetRows(workbook.Worksheets.FirstOrDefault());
        }

        var rows = ReadSheetRows(primary);
        var tabs = workbook.Worksheets.Where(s => !NonCategorySheets.Contains(s.Name.Trim())).ToList();
        foreach (var sheet in tabs)
        {
            var parent = sheet.Name.Trim();
            foreach (var row in ReadSheetRows(sheet))
            {
                if (string.IsNullOrWhiteSpace(Get(row, "ParentSlug")))
                {
                    row["ParentSlug"] = parent;
                }

                rows.Add(row);
            }
        }

        return Renumbered(rows, tabs.Count > 0);
    }

    private static IXLWorksheet? FindSheet(XLWorkbook workbook, string name) =>
        workbook.Worksheets.TryGetWorksheet(name, out var worksheet) ? worksheet : null;

    /// <summary>
    /// The rows of a sheet keyed by header. The header is the first used row, or — when <paramref name="headerKey"/> is given —
    /// the first of the top ten rows that has a cell with that text (a sheet may carry a banner above its headers).
    /// </summary>
    private static List<Dictionary<string, string>> ReadSheetRows(IXLWorksheet? worksheet, string? headerKey = null)
    {
        if (worksheet is null)
        {
            return [];
        }

        var headerRow = headerKey is null
            ? worksheet.FirstRowUsed()
            : worksheet.RowsUsed().Take(10).FirstOrDefault(r => r.CellsUsed().Any(c => string.Equals(c.GetString().Trim(), headerKey, StringComparison.OrdinalIgnoreCase)))
                ?? worksheet.FirstRowUsed();
        if (headerRow is null)
        {
            return [];
        }

        // Keyed by the header's own column: a blank header in between must not shift the cells after it.
        var headers = headerRow.CellsUsed()
            .Select(c => (Name: c.GetString().Trim(), Column: c.Address.ColumnNumber))
            .Where(h => h.Name.Length > 0)
            .ToList();

        var rows = new List<Dictionary<string, string>>();
        foreach (var row in worksheet.RowsUsed().Where(r => r.RowNumber() > headerRow.RowNumber()))
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, column) in headers)
            {
                dict[name] = CellText(row.Cell(column));
            }

            if (dict.Values.Any(v => v.Length > 0))
            {
                dict[RowKey] = row.RowNumber().ToString(CultureInfo.InvariantCulture);
                rows.Add(dict);
            }
        }

        return rows;
    }

    /// <summary>A date cell is read as an ISO date-time, so it parses the same whatever the sheet's display format is. Excel keeps a time as a fraction of a day, hence the rounding.</summary>
    private static string CellText(IXLCell cell) =>
        cell.DataType == XLDataType.DateTime
            ? cell.GetDateTime().AddMilliseconds(500).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)
            : cell.GetString().Trim();

    private static List<Dictionary<string, string>> ReadCsvRows(Stream stream)
    {
        using var reader = new StreamReader(stream);
        var lines = new List<string>();
        var pending = string.Empty;
        while (reader.ReadLine() is { } line)
        {
            // A quoted cell may span lines: the record goes on until its quotes are closed.
            pending = pending.Length == 0 ? line : $"{pending}\n{line}";
            if (pending.Count(c => c == '"') % 2 == 0)
            {
                lines.Add(pending);
                pending = string.Empty;
            }
        }

        if (pending.Length > 0)
        {
            lines.Add(pending);
        }

        if (lines.Count == 0)
        {
            throw new InvalidDataException("The file is empty.");
        }

        var headers = SplitCsvLine(lines[0]);
        var rows = new List<Dictionary<string, string>>();
        foreach (var line in lines.Skip(1))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var values = SplitCsvLine(line);
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < headers.Count && i < values.Count; i++)
            {
                dict[headers[i]] = values[i];
            }

            rows.Add(dict);
        }

        return rows;
    }

    private static List<string> SplitCsvLine(string line)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    inQuotes = false;
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == ',')
            {
                result.Add(current.ToString().Trim());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        result.Add(current.ToString().Trim());
        return result;
    }

    // ---------- row mappers ----------

    /// <summary>Holds the row's own number in its sheet, so every message names the row the admin sees in Excel.</summary>
    internal const string RowKey = "\u0001row";

    internal static int RowNumber(Dictionary<string, string> row, int index) =>
        row.TryGetValue(RowKey, out var number) ? int.Parse(number, CultureInfo.InvariantCulture) : index + 1;

    /// <summary>Rows gathered from several tabs are numbered in one run: two tabs have the same row numbers.</summary>
    private static List<Dictionary<string, string>> Renumbered(List<Dictionary<string, string>> rows, bool severalTabs)
    {
        if (severalTabs)
        {
            rows.ForEach(r => r.Remove(RowKey));
        }

        return rows;
    }

    private static string Get(Dictionary<string, string> row, string key) => row.GetValueOrDefault(key, string.Empty);

    private static ParsedCategoryRow ToCategoryRow(Dictionary<string, string> row, int index) => new(
        RowNumber(row, index),
        Get(row, "Slug"),
        Get(row, "NameEn"),
        NullIfEmpty(Get(row, "NameAr")),
        NullIfEmpty(Get(row, "ParentSlug")),
        string.IsNullOrWhiteSpace(Get(row, "IsActive")) ? null : ParseBool(Get(row, "IsActive"), true),
        OptionalInt(Get(row, "SortOrder")),
        ParseError: SortOrderProblem(Get(row, "SortOrder")));

    private static ParsedCollectionRow ToCollectionRow(Dictionary<string, string> row, int index) => new(
        RowNumber(row, index),
        Get(row, "Name"),
        NullIfEmpty(Get(row, "Description")),
        NullIfEmpty(Get(row, "Color")),
        NullIfEmpty(Get(row, "Icon")),
        NullIfEmpty(Get(row, "Parent")) ?? NullIfEmpty(Get(row, "ParentName")),
        OptionalInt(Get(row, "SortOrder")),
        NullIfEmpty(Get(row, "Key")),
        null,
        SplitList(Get(row, "ClearFields").Replace(';', ',')),
        SortOrderProblem(Get(row, "SortOrder")));

    private static ParsedProductRow ToProductRow(Dictionary<string, string> row, int index)
    {
        var nameEn = Get(row, "NameEn");
        var parentSkuCell = Get(row, "ParentSku");
        var parentSku = NullIfEmpty(parentSkuCell.Length > 0 ? parentSkuCell : Get(row, "SKU"));
        var importKey = Get(row, "ImportKey");
        if (string.IsNullOrWhiteSpace(importKey))
        {
            importKey = parentSku ?? nameEn;
        }

        return new ParsedProductRow(
            RowNumber(row, index),
            importKey,
            nameEn,
            NullIfEmpty(Get(row, "NameAr")),
            NullIfEmpty(Get(row, "DescriptionEn")),
            NullIfEmpty(Get(row, "DescriptionAr")),
            ParseNullableDecimal(Get(row, "Price")),
            Get(row, "CategorySlug"),
            NullIfEmpty(Get(row, "Status")),
            ParseInt(Get(row, "StockQuantity"), 100),
            [],
            SplitList(Get(row, "AdditionalCategorySlugs")),
            SplitList(Get(row, "CollectionNames")),
            null,
            null,
            null,
            parentSku,
            OptionalInt(Get(row, "SortOrder")),
            ParseOperation(Get(row, "Operation")),
            false,
            SplitList(Get(row, "ClearFields")),
            UnknownOperation(Get(row, "Operation")));
    }

    private static ParsedOptionGroupRow ToOptionGroupRow(Dictionary<string, string> row, int index) => new(
        Get(row, "ProductImportKey"),
        Get(row, "GroupKey"),
        Get(row, "DisplayName"),
        NullIfEmpty(Get(row, "ParentGroupKey")),
        OptionalInt(Get(row, "SortOrder")),
        ParseBool(Get(row, "IsRequired"), false),
        RowNumber(row, index),
        NullIfEmpty(Get(row, "DisplayNameAr")),
        Flag(Get(row, "IsConditional")) || NullIfEmpty(Get(row, "ParentGroupKey")) is not null);

    private static ParsedOptionRow ToOptionRow(Dictionary<string, string> row, int index) => new(
        Get(row, "ProductImportKey"),
        Get(row, "GroupKey"),
        Get(row, "Value"),
        Get(row, "Label"),
        OptionalInt(Get(row, "SortOrder")),
        RowNumber(row, index),
        NullIfEmpty(Get(row, "LabelAr")));

    private static ParsedVariantRow ToVariantRow(Dictionary<string, string> row, int index) => new(
        RowNumber(row, index),
        NullIfEmpty(Get(row, "Sku")),
        Get(row, "ProductImportKey"),
        ParseNullableDecimal(Get(row, "PriceOverride")),
        ParseNullableDecimal(Get(row, "ComparePrice")),
        NullIfEmpty(Get(row, "Status")),
        OptionalInt(Get(row, "LowStockThreshold")),
        null,
        SplitList(Get(row, "SelectedOptionValues")),
        null,
        ParseOperation(Get(row, "Operation")),
        Flag(Get(row, "ReplaceOptions")),
        OptionalInt(Get(row, "SortOrder")),
        ParseOptionPairs(Get(row, "SelectedOptionPairs")),
        SplitList(Get(row, "ClearFields")),
        UnknownOperation(Get(row, "Operation")));

    private static IReadOnlyList<KeyValuePair<string, string>> ParseOptionPairs(string value) =>
        value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(pair => pair.Split('=', 2, StringSplitOptions.TrimEntries))
            .Where(p => p.Length == 2 && p[0].Length > 0 && p[1].Length > 0)
            .Select(p => new KeyValuePair<string, string>(p[0], p[1]))
            .ToList();

    internal static int? OptionalInt(string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : null;

    /// <summary>A position that is not a whole number is reported: left alone it would look imported.</summary>
    internal static string? SortOrderProblem(string value) =>
        string.IsNullOrWhiteSpace(value) || OptionalInt(value) is not null ? null : Say($"SortOrder '{value}' is not a whole number.", $"قيمة SortOrder «{value}» ليست رقمًا صحيحًا.");

    /// <summary>The cell's text when it is not an operation we know, so a typo is reported instead of running as Auto.</summary>
    internal static string? UnknownOperation(string value) =>
        value.Length == 0 || (Enum.TryParse<CatalogImportOperation>(value, ignoreCase: true, out var operation) && Enum.IsDefined(operation)) ? null : value;

    private static CatalogImportOperation ParseOperation(string value) =>
        Enum.TryParse<CatalogImportOperation>(value, ignoreCase: true, out var operation) ? operation : CatalogImportOperation.Auto;

    private static bool Flag(string value) =>
        value.Equals("yes", StringComparison.OrdinalIgnoreCase)
        || value.Equals("true", StringComparison.OrdinalIgnoreCase)
        || value.Equals("1", StringComparison.OrdinalIgnoreCase);

    private static ParsedCodeRow ToCodeRow(Dictionary<string, string> row, int index) => new(
        RowNumber(row, index),
        Get(row, "VariantSku"),
        Get(row, "Code"),
        NullIfEmpty(Get(row, "SerialNumber")),
        NullIfEmpty(Get(row, "Pin")),
        ParseNullableDecimal(Get(row, "PurchaseCost")),
        string.IsNullOrWhiteSpace(Get(row, "Currency")) ? "USD" : Get(row, "Currency").ToUpperInvariant(),
        ParseNullableDate(Get(row, "ExpirationDate")),
        NullIfEmpty(Get(row, "BatchName")));

    internal static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    internal static bool ParseBool(string value, bool defaultValue) =>
        bool.TryParse(value, out var result) ? result : defaultValue;

    internal static int ParseInt(string value, int defaultValue) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : defaultValue;

    internal static decimal ParseDecimal(string value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var result) ? result : -1m;

    internal static decimal? ParseNullableDecimal(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : ParseDecimal(value);

    internal static DateTimeOffset? ParseNullableDate(string value) =>
        string.IsNullOrWhiteSpace(value) ? null
            : DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var result) ? result : null;

    internal static List<string> SplitList(string value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
