using ClosedXML.Excel;
using HAMBOX.Modules.Catalog.Application.Features.ImportExport;
using HAMBOX.Modules.Catalog.Application.Features.ImportExport.GetImportLookups;
using HAMBOX.Modules.Catalog.Domain.Enums;

namespace HAMBOX.Modules.Catalog.Infrastructure.Packaging;

/// <summary>
/// Writes the client's sheet layouts (Categories, Products, Pricing, Stock): as empty templates to fill in, and as the
/// export of the catalog. <see cref="ClientSheets"/> reads the same layouts back.
/// </summary>
internal static class ClientSheetsWriter
{
    public static readonly string[] CategoryHeaders =
        ["NameEN", "DescriptionEN", "Status", "CategoryType", "ParentCategoryKey", "FilterGroups", "ExcludedFilterGroups", "Slug", "NameAR", "DescriptionAR", "CategoryKey", "SortOrder"];

    /// <summary>The admin-only internal categories have a sheet of their own: the Categories sheet has no colour or icon column.</summary>
    public const string InternalCategoriesSheet = "Internal Categories";

    public static readonly string[] InternalCategoryHeaders = ["Key", "Name", "Description", "Color", "Icon", "Parent", "SortOrder", "ClearFields"];

    public const string FilterListsSheet = "Filter Lists";

    public static readonly string[] FilterListHeaders =
        ["CategorySlug", "CategoryName", "ListState", "FilterKey", "FilterName", "SortOrder", "Visible", "NameEN", "NameAR", "ShowWhenFilter", "ShowWhenValues", "SearchBox", "Operation", "ClearFields"];

    private static readonly string[] FilterReferenceHeaders = ["FilterKey", "Name", "ComesFrom", "Active", "Values"];

    public static readonly string[] ProductHeaders =
        ["SKU", "NameEN", "DescriptionEN", "Status", "RecordType", "ParentSKU", "VariantGroups", "AdditionalDescriptionEN", "PrimaryCategory", "AdditionalCategories", "InternalCategories", "MainImageRef", "NameAR", "DescriptionAR", "AdditionalDescriptionAR", "VariantOptions", "Operation", "GroupRules", "SortOrder", "ClearFields", "ReplaceOptions", "OwnFields", "MaxPerOrder", "MaxPerDay", "ManualReview", "EliteExempt"];

    public static readonly string[] OptionGroupHeaders =
        ["ProductImportKey", "GroupKey", "DisplayName", "DisplayNameAr", "ParentGroupKey", "SortOrder", "IsRequired"];

    public static readonly string[] OptionHeaders =
        ["ProductImportKey", "GroupKey", "Value", "Label", "LabelAr", "SortOrder"];

    public static readonly string[] PricingHeaders =
        ["Product Name", "Currency", "Cost Price", "Normal Price", "Sale Price", "Elite Price", "Normal Margin %", "Sale Margin %", "Elite Margin %", "Sale Start", "Sale End", "SKU", "Compare-at Price", "ClearFields"];

    public static readonly string[] StockHeaders = ["SKU", "ProductName", "EntryMode", "StockData", "InternalNote"];

    private const int PricingFirstRow = 3;
    private const int PricingTemplateRows = 500;
    private const int DropdownLastRow = 2000;
    private const int MaxCodesPerCell = 500;

    private static readonly string[] CategoryStatuses = ["Draft", "Active", "Inactive"];
    private static readonly string[] CategoryTypes = ["Public", "Internal"];
    private static readonly string[] RecordTypes = ["Parent", "Variant"];
    private static readonly string[] EntryModes = ["PerLine", "WholeEntry"];

    // ---------- templates ----------

    public static bool Handles(CatalogImportEntityType entityType) =>
        entityType is CatalogImportEntityType.Categories or CatalogImportEntityType.Products
            or CatalogImportEntityType.Collections or CatalogImportEntityType.Pricing or CatalogImportEntityType.Codes or CatalogImportEntityType.FilterLists;

    public static byte[] Template(CatalogImportEntityType entityType, CatalogImportLookups lookups)
    {
        using var workbook = new XLWorkbook();
        switch (entityType)
        {
            case CatalogImportEntityType.Categories:
            case CatalogImportEntityType.Collections:
                return Sheet(entityType, ParsedCatalogPackage.Empty);
            case CatalogImportEntityType.FilterLists:
                return FilterLists([], lookups.Filters ?? []);
            case CatalogImportEntityType.Products:
                var products = Header(workbook.Worksheets.Add("Products"), ProductHeaders);
                Dropdown(products, 4, lookups.ProductStatuses);
                Dropdown(products, 5, RecordTypes);
                Instructions(workbook, ProductNotes);
                break;
            case CatalogImportEntityType.Pricing:
                WritePricing(workbook, [], [], PricingTemplateRows);
                Instructions(workbook, PricingNotes);
                break;
            default:
                var stock = Header(workbook.Worksheets.Add("Stock"), StockHeaders);
                Dropdown(stock, 3, EntryModes);
                Instructions(workbook, StockNotes);
                break;
        }

        return Save(workbook);
    }

    // ---------- export ----------

    /// <summary>The filter lists, then every filter a list can carry, for looking keys and values up.</summary>
    public static byte[] FilterLists(IReadOnlyList<string[]> rows, IReadOnlyList<CatalogFilter> filters)
    {
        using var workbook = new XLWorkbook();
        var sheet = Header(workbook.Worksheets.Add(FilterListsSheet), FilterListHeaders);
        sheet.Range(2, 1, Math.Max(rows.Count + 1, DropdownLastRow), FilterListHeaders.Length).Style.NumberFormat.Format = "@"; // or Excel turns a typed 1-5 into a date
        for (var i = 0; i < rows.Count; i++)
        {
            WriteRow(sheet, i + 2, rows[i]);
        }

        Dropdown(sheet, 7, ["yes", "no"]);
        Dropdown(sheet, 12, ["Remove", "Exclude", "Replace", "Inherit"]);
        Finish(sheet);

        var reference = Header(workbook.Worksheets.Add("Filters"), FilterReferenceHeaders);
        for (var i = 0; i < filters.Count; i++)
        {
            var f = filters[i];
            var values = string.Join(" | ", f.Values.Select(v => v.Value));
            WriteRow(reference, i + 2, [f.Key, f.Name, f.IsFromLibrary ? "Filter library" : "Product options", f.IsActive ? "yes" : "no", values.Length > 30_000 ? values[..30_000] : values]);
        }

        Finish(reference);
        Instructions(workbook, FilterListNotes);
        return Save(workbook);
    }

    /// <summary>One kind of record on its own: the same sheet as its template, filled in.</summary>
    public static byte[] Sheet(CatalogImportEntityType entityType, ParsedCatalogPackage package)
    {
        using var workbook = new XLWorkbook();
        if (entityType == CatalogImportEntityType.Collections)
        {
            var sheet = Header(workbook.Worksheets.Add(InternalCategoriesSheet), InternalCategoryHeaders);
            for (var i = 0; i < package.Collections.Count; i++)
            {
                var c = package.Collections[i];
                WriteRow(sheet, i + 2, [c.Key ?? string.Empty, c.Name, c.Description ?? string.Empty, InternalCategoryColors.ToSheet(c.Color) ?? string.Empty, c.Icon ?? string.Empty, c.ParentName ?? string.Empty]);
                sheet.Cell(i + 2, 7).Value = c.SortOrder;
            }

            Dropdown(sheet, 4, InternalCategoryColors.Labels, strict: false); // a hex colour may be typed instead
            Finish(sheet);
            Instructions(workbook, InternalCategoryNotes);
        }
        else if (entityType == CatalogImportEntityType.Pricing)
        {
            WritePricing(workbook, package.Prices ?? [], []);
            Instructions(workbook, PricingNotes);
        }
        else
        {
            var sheet = Header(workbook.Worksheets.Add("Categories"), CategoryHeaders);
            WriteCategories(sheet, package);
            Dropdown(sheet, 3, CategoryStatuses);
            Dropdown(sheet, 4, CategoryTypes);
            Instructions(workbook, CategoryNotes);
        }

        return Save(workbook);
    }

    public static byte[] Workbook(ParsedCatalogPackage package)
    {
        using var workbook = new XLWorkbook();
        WriteCategories(Header(workbook.Worksheets.Add("Categories"), CategoryHeaders), package);
        var variantNames = WriteProducts(Header(workbook.Worksheets.Add("Products"), ProductHeaders), package);

        WriteOptionSheets(workbook, package);

        WritePricing(workbook, package.Prices ?? [], variantNames);

        if (package.Codes.Count > 0)
        {
            WriteStock(Header(workbook.Worksheets.Add("Stock"), StockHeaders), package, variantNames);
        }

        return Save(workbook);
    }

    /// <summary>The Pricing sheet: the given prices, then blank rows ready to fill in.</summary>
    private static void WritePricing(XLWorkbook workbook, IReadOnlyList<ParsedPriceRow> prices, Dictionary<string, string> variantNames, int blankRows = 0)
    {
        var pricing = workbook.Worksheets.Add("Pricing");
        PricingHeader(pricing);
        for (var i = 0; i < prices.Count; i++)
        {
            var p = prices[i];
            var row = PricingFirstRow + i;
            PricingRowFormat(pricing, row);
            pricing.Cell(row, 1).Value = p.ProductName ?? variantNames.GetValueOrDefault(p.Sku, string.Empty);
            pricing.Cell(row, 2).Value = p.Currency;
            SetAmount(pricing.Cell(row, 3), p.CostPrice);
            SetAmount(pricing.Cell(row, 4), p.NormalPrice);
            SetAmount(pricing.Cell(row, 5), p.SalePrice);
            SetAmount(pricing.Cell(row, 6), p.ElitePrice);
            SetAmount(pricing.Cell(row, 13), p.CompareAtPrice);
            if (p.SaleStart is { } start)
            {
                SetMoment(pricing.Cell(row, 10), CatalogSaleWindow.StartCell(start));
            }

            if (p.SaleEnd is { } end)
            {
                SetMoment(pricing.Cell(row, 11), CatalogSaleWindow.EndCell(end));
            }

            pricing.Cell(row, 12).Value = p.Sku;
        }

        for (var row = PricingFirstRow + prices.Count; row < PricingFirstRow + prices.Count + blankRows; row++)
        {
            pricing.Cell(row, 2).Value = "USD";
            PricingRowFormat(pricing, row);
        }

        pricing.Range(PricingFirstRow, 2, Math.Max(DropdownLastRow, PricingFirstRow + prices.Count), 2)
            .CreateDataValidation().List(Quoted(CatalogImportMatcher.PriceCurrencies), true);
    }

    private static void SetMoment(IXLCell cell, (DateTime Value, bool HasTime) moment)
    {
        cell.Value = DateTime.SpecifyKind(moment.Value, DateTimeKind.Unspecified);
        if (moment.HasTime)
        {
            cell.Style.NumberFormat.Format = "yyyy-mm-dd hh:mm:ss";
        }
    }

    private static void WriteCategories(IXLWorksheet sheet, ParsedCatalogPackage package)
    {
        for (var i = 0; i < package.Categories.Count; i++)
        {
            var c = package.Categories[i];
            var row = i + 2;
            sheet.Cell(row, 1).Value = c.NameEn;
            sheet.Cell(row, 2).Value = c.DescriptionEn ?? string.Empty;
            sheet.Cell(row, 3).Value = CatalogImportMatcher.CategoryStatus(c) ?? "Active";
            sheet.Cell(row, 4).Value = "Public";
            sheet.Cell(row, 5).Value = c.ParentSlug ?? string.Empty;
            sheet.Cell(row, 6).Value = string.Join(";", c.FilterGroups ?? []);
            sheet.Cell(row, 7).Value = string.Join(";", c.ExcludedFilterGroups ?? []);
            sheet.Cell(row, 8).Value = c.Slug;
            sheet.Cell(row, 9).Value = c.NameAr ?? string.Empty;
            sheet.Cell(row, 10).Value = c.DescriptionAr ?? string.Empty;
            sheet.Cell(row, 11).Value = c.Slug;
            sheet.Cell(row, 12).Value = c.SortOrder;
        }

        // Internal categories (the system's collections) follow the public ones, linked to each other by their own keys.
        var offset = package.Categories.Count;
        for (var i = 0; i < package.Collections.Count; i++)
        {
            var c = package.Collections[i];
            var row = offset + i + 2;
            sheet.Cell(row, 1).Value = c.Name;
            sheet.Cell(row, 2).Value = c.Description ?? string.Empty;
            sheet.Cell(row, 3).Value = "Active";
            sheet.Cell(row, 4).Value = "Internal";
            sheet.Cell(row, 5).Value = c.ParentKey ?? (c.ParentName is null ? string.Empty : InternalKey(c.ParentName));
            sheet.Cell(row, 11).Value = c.Key ?? InternalKey(c.Name);
            sheet.Cell(row, 12).Value = c.SortOrder;
        }

        Finish(sheet);
    }

    private static string InternalKey(string name) => $"INT-{CatalogSlug.From(name).ToUpperInvariant()}";

    /// <summary>Writes each product as a Parent row followed by its Variant rows; returns each variant SKU's display name.</summary>
    private static Dictionary<string, string> WriteProducts(IXLWorksheet sheet, ParsedCatalogPackage package)
    {
        var categoryBySlug = package.Categories
            .GroupBy(c => c.Slug, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        string Path(string slug)
        {
            var names = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var current = slug;
            while (current is not null && seen.Add(current) && categoryBySlug.TryGetValue(current, out var category))
            {
                names.Insert(0, category.NameEn);
                current = category.ParentSlug;
            }

            return names.Count == 0 ? slug : string.Join(" > ", names);
        }

        var groupsByProduct = package.OptionGroups.GroupBy(g => g.ProductImportKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderBy(x => x.SortOrder).ToList(), StringComparer.OrdinalIgnoreCase);
        var variantsByProduct = package.Variants.GroupBy(v => v.ProductImportKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var groupOfValue = package.Options
            .GroupBy(o => (o.ProductImportKey.ToUpperInvariant(), o.Value.ToUpperInvariant()))
            .ToDictionary(g => g.Key, g => g.First().GroupKey);

        var variantNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var takenCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var row = 2;
        foreach (var product in package.Products)
        {
            var parentCode = string.IsNullOrWhiteSpace(product.ParentSku) ? ParentCode(product.ImportKey, takenCodes) : product.ParentSku;
            takenCodes.Add(parentCode);
            var groups = groupsByProduct.GetValueOrDefault(product.ImportKey) ?? [];

            sheet.Cell(row, 1).Value = parentCode;
            sheet.Cell(row, 2).Value = product.NameEn;
            sheet.Cell(row, 3).Value = product.DescriptionEn ?? string.Empty;
            sheet.Cell(row, 4).Value = product.Status ?? string.Empty;
            sheet.Cell(row, 5).Value = "Parent";
            sheet.Cell(row, 6).Value = parentCode;
            sheet.Cell(row, 7).Value = string.Join(", ", groups.Select(g => g.Key).Distinct(StringComparer.OrdinalIgnoreCase));
            sheet.Cell(row, 8).Value = product.AdditionalDescriptionEn ?? string.Empty;
            sheet.Cell(row, 9).Value = Path(product.CategorySlug);
            sheet.Cell(row, 10).Value = string.Join("; ", product.AdditionalCategorySlugs.Select(Path));
            sheet.Cell(row, 11).Value = string.Join("; ", product.CollectionNames ?? []);
            sheet.Cell(row, 12).Value = product.ImagePaths.Count > 0 ? System.IO.Path.GetFileName(product.ImagePaths[0]) : string.Empty;
            sheet.Cell(row, 13).Value = product.NameAr ?? string.Empty;
            sheet.Cell(row, 14).Value = product.DescriptionAr ?? string.Empty;
            sheet.Cell(row, 15).Value = product.AdditionalDescriptionAr ?? string.Empty;
            sheet.Cell(row, 17).Value = product.Operation == CatalogImportOperation.Auto ? string.Empty : product.Operation.ToString();
            var groupRules = string.Join("; ", groups.Select(g =>
            {
                var required = g.IsRequired ? "Required" : "Optional";
                var parent = g.ParentKey is null ? string.Empty : $":{g.ParentKey}";
                return $"{g.Key}:{g.DisplayName}:{required}{parent}";
            }));
            sheet.Cell(row, 18).Value = groupRules;
            sheet.Cell(row, 19).Value = product.SortOrder?.ToString() ?? string.Empty;
            WriteLimits(sheet, row, product.Limits, false);
            row++;

            foreach (var variant in variantsByProduct.GetValueOrDefault(product.ImportKey) ?? [])
            {
                var picked = (variant.SelectedOptionPairs is { Count: > 0 } ? variant.SelectedOptionPairs.Select(p => (p.Key, p.Value)) : variant.SelectedOptionValues
                        .Select(value => (Key: groupOfValue.GetValueOrDefault((product.ImportKey.ToUpperInvariant(), value.ToUpperInvariant()), string.Empty), Value: value)))
                    .Where(p => p.Value.Length > 0)
                    .Distinct()
                    .ToList();
                var nameValues = picked.Select(p => p.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var name = nameValues.Count == 0 ? product.NameEn : $"{product.NameEn} - {string.Join(" - ", nameValues)}";
                if (variant.Sku is not null)
                {
                    variantNames[variant.Sku] = name;
                }

                var own = variant.Content ?? new ParsedVariantContent();
                sheet.Cell(row, 1).Value = variant.Sku ?? string.Empty;
                sheet.Cell(row, 2).Value = own.NameEn ?? name;
                sheet.Cell(row, 3).Value = own.DescriptionEn ?? string.Empty;
                sheet.Cell(row, 9).Value = own.CategorySlug is { } ownCategory ? Path(ownCategory) : string.Empty;
                sheet.Cell(row, 10).Value = OwnList(own.AdditionalCategorySlugs?.Select(Path));
                sheet.Cell(row, 11).Value = OwnList(own.CollectionNames);
                sheet.Cell(row, 12).Value = own.ImageUrl ?? string.Empty;
                sheet.Cell(row, 13).Value = own.NameAr ?? string.Empty;
                sheet.Cell(row, 14).Value = own.DescriptionAr ?? string.Empty;
                sheet.Cell(row, 15).Value = own.AdditionalDescriptionAr ?? string.Empty;
                sheet.Cell(row, 22).Value = string.Join("; ", own.OwnFields ?? []);
                sheet.Cell(row, 4).Value = variant.Status ?? string.Empty;
                sheet.Cell(row, 5).Value = "Variant";
                sheet.Cell(row, 6).Value = parentCode;
                sheet.Cell(row, 8).Value = variant.Description ?? string.Empty;
                sheet.Cell(row, 16).Value = string.Join("; ", picked.Where(p => p.Key.Length > 0).Select(p => $"{p.Key}={p.Value}"));
                sheet.Cell(row, 17).Value = variant.Operation == CatalogImportOperation.Auto ? string.Empty : variant.Operation.ToString();
                sheet.Cell(row, 19).Value = variant.SortOrder?.ToString() ?? string.Empty;
                sheet.Cell(row, 21).Value = variant.ReplaceOptions ? "Yes" : string.Empty;
                WriteLimits(sheet, row, variant.Limits, true);
                row++;
            }
        }

        Finish(sheet);
        return variantNames;
    }

    private static void WriteLimits(IXLWorksheet sheet, int row, ParsedLimits? limits, bool own)
    {
        if (limits is null)
        {
            return;
        }

        var cells = ParsedLimits.Cells(limits.On(ParsedLimits.Unlimited), own);
        for (var i = 0; i < cells.Length; i++)
        {
            sheet.Cell(row, 23 + i).Value = cells[i];
        }
    }

    private static string OwnList(IEnumerable<string>? items) =>
        items is null ? string.Empty : string.Join("; ", items) is { Length: > 0 } text ? text : ParsedVariantContent.None;

    /// <summary>The display names (English and Arabic) and order of each product's option groups and options, which the Products sheet has no column for.</summary>
    private static void WriteOptionSheets(XLWorkbook workbook, ParsedCatalogPackage package)
    {
        if (package.OptionGroups.Count == 0)
        {
            return;
        }

        var parentCode = package.Products
            .GroupBy(p => p.ImportKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().ParentSku ?? g.Key, StringComparer.OrdinalIgnoreCase);
        string Code(string key) => parentCode.GetValueOrDefault(key, key);

        var groups = Header(workbook.Worksheets.Add("Variant Groups"), OptionGroupHeaders);
        for (var i = 0; i < package.OptionGroups.Count; i++)
        {
            var g = package.OptionGroups[i];
            string[] cells = [Code(g.ProductImportKey), g.Key, g.DisplayName, g.DisplayNameAr ?? string.Empty, g.ParentKey ?? string.Empty, g.SortOrder?.ToString() ?? string.Empty, g.IsRequired ? "True" : "False"];
            WriteRow(groups, i + 2, cells);
        }

        var options = Header(workbook.Worksheets.Add("Variant Options"), OptionHeaders);
        for (var i = 0; i < package.Options.Count; i++)
        {
            var o = package.Options[i];
            string[] cells = [Code(o.ProductImportKey), o.GroupKey, o.Value, o.Label, o.LabelAr ?? string.Empty, o.SortOrder?.ToString() ?? string.Empty];
            WriteRow(options, i + 2, cells);
        }

        Finish(groups);
        Finish(options);
    }

    private static void WriteRow(IXLWorksheet sheet, int row, string[] cells)
    {
        for (var c = 0; c < cells.Length; c++)
        {
            sheet.Cell(row, c + 1).Value = cells[c];
        }
    }

    /// <summary>The parent's SKU cell: a product has no SKU of its own (its variants do), so a short stable code stands in.</summary>
    private static string ParentCode(string importKey, HashSet<string> taken)
    {
        var plain = Guid.TryParse(importKey, out var id) ? $"P-{id.ToString("N")[..8].ToUpperInvariant()}" : importKey;
        var code = plain;
        for (var n = 2; !taken.Add(code); n++)
        {
            code = $"{plain}-{n}";
        }

        return code;
    }

    private static void WriteStock(IXLWorksheet sheet, ParsedCatalogPackage package, Dictionary<string, string> variantNames)
    {
        var row = 2;
        foreach (var group in package.Codes.GroupBy(c => (c.VariantSku, Note: c.Notes ?? string.Empty)))
        {
            foreach (var chunk in group.Chunk(MaxCodesPerCell))
            {
                sheet.Cell(row, 1).Value = group.Key.VariantSku;
                sheet.Cell(row, 2).Value = variantNames.GetValueOrDefault(group.Key.VariantSku, string.Empty);
                sheet.Cell(row, 3).Value = "PerLine";
                sheet.Cell(row, 4).Value = string.Join("\n", chunk.Select(c => c.Code));
                sheet.Cell(row, 4).Style.Alignment.WrapText = true;
                sheet.Cell(row, 5).Value = group.Key.Note;
                row++;
            }
        }

        Finish(sheet);
    }

    // ---------- shared sheet helpers ----------

    private static IXLWorksheet Header(IXLWorksheet sheet, string[] headers)
    {
        for (var i = 0; i < headers.Length; i++)
        {
            var cell = sheet.Cell(1, i + 1);
            cell.Value = headers[i];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF2FF");
        }

        sheet.SheetView.FreezeRows(1);
        return sheet;
    }

    private static void Finish(IXLWorksheet sheet) => sheet.Columns().AdjustToContents(1, 60);

    private static void PricingHeader(IXLWorksheet sheet)
    {
        (string Text, int From, int To)[] banner =
            [("PRODUCT DETAILS", 1, 2), ("COST", 3, 3), ("SELLING PRICES", 4, 6), ("MARGINS • AUTO", 7, 9), ("SALE PERIOD", 10, 11), ("SKU IDENTITY", 12, 12), ("OPTIONAL", 13, 14)];
        foreach (var (text, from, to) in banner)
        {
            var range = sheet.Range(1, from, 1, to);
            range.Merge();
            range.Value = text;
            range.Style.Font.Bold = true;
            range.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }

        for (var i = 0; i < PricingHeaders.Length; i++)
        {
            var cell = sheet.Cell(2, i + 1);
            cell.Value = PricingHeaders[i];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF2FF");
            sheet.Cell(1, i + 1).Style.Fill.BackgroundColor = XLColor.FromHtml("#E0E7FF");
        }

        sheet.SheetView.FreezeRows(2);
    }

    private static void PricingRowFormat(IXLWorksheet sheet, int row)
    {
        // The margins are the sheet's own arithmetic (price minus cost over price) and are ignored on import.
        sheet.Cell(row, 7).FormulaA1 = $"IF(OR(C{row}=\"\",D{row}=\"\",D{row}<=0),\"\",(D{row}-C{row})/D{row})";
        sheet.Cell(row, 8).FormulaA1 = $"IF(OR(C{row}=\"\",E{row}=\"\",E{row}<=0),\"\",(E{row}-C{row})/E{row})";
        sheet.Cell(row, 9).FormulaA1 = $"IF(OR(C{row}=\"\",F{row}=\"\",F{row}<=0),\"\",(F{row}-C{row})/F{row})";
        sheet.Range(row, 3, row, 6).Style.NumberFormat.Format = "#,##0.00";
        sheet.Cell(row, 13).Style.NumberFormat.Format = "#,##0.00";
        sheet.Range(row, 7, row, 9).Style.NumberFormat.Format = "0.00%";
        sheet.Range(row, 10, row, 11).Style.NumberFormat.Format = "yyyy-mm-dd";
    }

    private static void SetAmount(IXLCell cell, decimal? amount)
    {
        if (amount is { } value)
        {
            cell.Value = value;
        }
    }

    private static void Dropdown(IXLWorksheet sheet, int column, IEnumerable<string> values, bool strict = true)
    {
        var validation = sheet.Range(2, column, DropdownLastRow, column).CreateDataValidation();
        validation.List(Quoted(values), true);
        validation.ShowErrorMessage = strict;
    }

    // A literal list source must be a quoted string or Excel rejects the file as corrupt.
    private static string Quoted(IEnumerable<string> values) => $"\"{string.Join(",", values)}\"";

    private static void Instructions(XLWorkbook workbook, (string Column, string Required, string Description)[] notes)
    {
        var sheet = workbook.Worksheets.Add("Instructions");
        sheet.Cell(1, 1).Value = "Column";
        sheet.Cell(1, 2).Value = "Required";
        sheet.Cell(1, 3).Value = "Description";
        sheet.Range(1, 1, 1, 3).Style.Font.Bold = true;
        for (var i = 0; i < notes.Length; i++)
        {
            sheet.Cell(i + 2, 1).Value = notes[i].Column;
            sheet.Cell(i + 2, 2).Value = notes[i].Required;
            sheet.Cell(i + 2, 3).Value = notes[i].Description;
        }

        sheet.Columns().AdjustToContents(1, 120);
    }

    private static byte[] Save(XLWorkbook workbook)
    {
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    // ---------- the Instructions tab of each template ----------

    private static readonly (string, string, string)[] CategoryNotes =
    [
        ("NameEN", "Yes", "Category name in English."),
        ("DescriptionEN / DescriptionAR", "No", "Short text shown on the category page."),
        ("Status", "No", "Draft, Active or Inactive. Blank keeps an existing category as it is; a new one starts Inactive. Draft and Inactive categories are hidden from the storefront."),
        ("CategoryType", "No", "Public (shown on the storefront) or Internal (an admin-only grouping, e.g. 'Redeem Code', kept under Internal Categories; never shown to customers). An Internal row only uses its name, description, parent and sort order."),
        ("ParentCategoryKey", "No", "The CategoryKey of the parent category row (or an existing category's slug). Blank for a top-level category."),
        ("FilterGroups", "No", "Filter groups this category adds to the ones it inherits from its parent, separated by ';' (e.g. Price;Region;ProductType)."),
        ("ExcludedFilterGroups", "No", "Inherited filter groups this category drops, separated by ';'."),
        ("Slug", "No", "URL name (lower-case letters, digits, dashes). Blank: made from NameEN. An existing slug updates that category."),
        ("NameAR", "No", "Category name in Arabic."),
        ("DescriptionAR", "No", "Arabic description."),
        ("CategoryKey", "No", "A key of your own that other rows use in ParentCategoryKey. Only needs to be unique inside this file. Our export writes the slug here, so it also finds an existing category when Slug and NameEN are blank."),
        ("SortOrder", "No", "Position among its siblings: a whole number, smallest first."),
        ("ClearFields", "No", "Add this column to empty something: ParentCategoryKey, DescriptionEN, DescriptionAR, FilterGroups or ExcludedFilterGroups, separated by ';'. A blank cell otherwise keeps what is there."),
    ];

    private static readonly (string, string, string)[] InternalCategoryNotes =
    [
        ("Key", "No", "Identifies the category. Our export writes it: keep it, and the row can be renamed or moved. For a new category leave it blank, or type a key of your own for other rows of this file to use in Parent."),
        ("Name", "New rows", "The category's name. Internal categories are for the admin only and are never shown to customers."),
        ("Description", "No", "An internal note about what it is for."),
        ("Color", "No", $"One of {string.Join(", ", InternalCategoryColors.Labels)}, or a hex colour such as #22C55E."),
        ("Icon", "No", "A PrimeIcons class name, e.g. pi pi-star."),
        ("Parent", "No", "The parent's name, its path (Suppliers > Bamboo) or its Key. Blank keeps the current parent; a new category goes to the top level."),
        ("SortOrder", "No", "Position among its siblings: a whole number, smallest first."),
        ("ClearFields", "No", "Fields to empty, separated by ';': Parent, Description, Color or Icon. A blank cell otherwise keeps what is there."),
    ];

    private static readonly (string, string, string)[] FilterListNotes =
    [
        ("CategorySlug", "Yes", $"The category whose list this row is about. {ParsedFilterListRow.DefaultSlug} is the store's default list, which categories without a list of their own follow. Categories that are not in the file keep their lists."),
        ("CategoryName / ListState / FilterName", "No", "For your reference only. ListState says whether the category has its own list or which one it follows; typing in it does nothing (use Operation)."),
        ("FilterKey", "To change a filter", "The filter's key, from the Filters tab: a filter of the library or a product option group. Our export writes one row without a key for a category that follows another list; it changes nothing."),
        ("SortOrder", "No", "The filter's place on the list: 1 is the first. Blank keeps its place; a new filter goes to the end."),
        ("Visible", "No", "yes or no. no keeps the filter on the list with its settings but hides it from customers."),
        ("NameEN / NameAR", "No", "The name customers see in this category instead of the filter's own name."),
        ("ShowWhenFilter / ShowWhenValues", "No", "Show the filter only after the customer picks one of these values of another filter of the same list. Several values are separated by |."),
        ("SearchBox", "No", "yes puts a search box inside the filter, for long lists of values. Blank keeps what is there; a new filter has none."),
        ("Operation", "No", "Blank adds the filter or changes the cells you filled. Remove takes it off this list. Exclude hides it. Replace (on every row of the category) makes these rows the whole list. Inherit (one row, FilterKey blank) deletes the category's own list so that it follows its parent again. The filter itself is never deleted."),
        ("ClearFields", "No", "Cells to empty, separated by ';': NameEN, NameAR, ShowWhen. A blank cell otherwise keeps what is there."),
        ("Categories that follow a list", "", "The first change to such a category gives it a list of its own, copied from the one it follows. From then on it no longer changes with it."),
    ];

    private static readonly (string, string, string)[] ProductNotes =
    [
        ("SKU", "Yes", "Parent: any code of your own that its variants name in ParentSKU. Variant: the variant's real SKU."),
        ("NameEN / NameAR", "Yes / No", "Parent: the product name. Variant: its name is built from its options, and NameEN is used to read them when VariantOptions is blank; to give it a name of its own, list NameEN / NameAR in OwnFields."),
        ("DescriptionEN / DescriptionAR", "No", "Product description. Variant: fill it only when this variant has a description of its own; blank follows the parent."),
        ("Status", "No", "Draft, Active, Inactive or Archived. Blank leaves it as it is. A new product is always created as Draft. An existing one can be made Active when it has an Active variant with a price."),
        ("RecordType", "Yes", "Parent (the product) or Variant (one sellable option combination)."),
        ("ParentSKU", "New variants", "The SKU of the parent this variant belongs to: a row of this file (in any order) or an existing product. May stay blank when updating an existing variant."),
        ("VariantGroups", "No", "Parent: the option groups, separated by commas (e.g. Duration, Region)."),
        ("AdditionalDescriptionEN / AR", "No", "Parent: extra text under the description (plan details, restrictions). Variant: text shown with that option."),
        ("PrimaryCategory", "Parents", "The category as a path of names, e.g. Xbox > Subscriptions > Game Pass. A category that does not exist is reported, and is created only if you approve it. Blank on an existing product leaves its category as it is."),
        ("AdditionalCategories", "No", "More category paths, separated by ';'."),
        ("InternalCategories", "No", "Internal (admin-only) category names, separated by ';'. One that does not exist is reported, and is created only if you approve it. The list replaces the current one; blank leaves it as it is. Variant (also for the two category columns above): fill it only when this variant differs from its parent; (none) means it is in none; blank changes nothing."),
        ("MainImageRef", "No", "Parent: a reference only; add images on the product page. Variant: the address of a picture of its own (https://... or /uploads/...)."),
        ("VariantOptions", "No", "Variant: the option in each group, e.g. Duration=1 Month; Region=US. When blank the options are read from NameEN (Parent - 1 Month - US), which needs exactly one value per group."),
        ("Operation", "No", "Auto, Create, Update, Move, Replace or Skip; anything else is an error. Blank/Auto follows the wizard's duplicate strategy; the others apply that named action only."),
        ("GroupRules", "No", "Parent: Duration:Duration:Required;Region:Region:Optional:Duration=1 Month. Marks a group optional, or conditional on the option that reveals it."),
        ("SortOrder", "No", "Display position of a parent or variant. Blank keeps the current value."),
        ("ClearFields", "No", "Semicolon-separated fields to clear explicitly (e.g. Description;AdditionalDescription). Variant: Name, Description, AdditionalDescription, PrimaryCategory, AdditionalCategories, InternalCategories, MainImageRef and PurchaseLimits make it follow its parent again. Blank cells otherwise preserve existing data."),
        ("ReplaceOptions", "Variants", "Yes/No. Yes replaces the variant's option set with VariantOptions, removing obsolete assignments; an empty VariantOptions clears them. Without it only the groups named in VariantOptions change."),
        ("OwnFields", "Variants", "The columns this variant has a value of its own in (our export fills it). Needed only for NameEN and NameAR, which are otherwise read as the built name."),
        ("MaxPerOrder / MaxPerDay", "No", "The most one order may hold, and the most one customer may buy in a day: a whole number, or (none) for no maximum. Blank changes nothing."),
        ("ManualReview / EliteExempt", "No", "yes or no: whether orders wait for a review by hand, and whether Elite members are exempt from the limits. Variant: these four columns are blank while it follows its parent. Filling one gives it limits of its own, and the other three are taken over from the parent."),
    ];

    private static readonly (string, string, string)[] PricingNotes =
    [
        ("Product Name", "No", "For your reference only."),
        ("Currency", "Yes", "USD, EUR, EGP or SAR. Amounts are converted to USD, the stored currency, at the current exchange rate; the check shows the converted price before you import."),
        ("Cost Price", "No", "What the variant costs you. Only staff allowed to see costs can fill it."),
        ("Normal Price", "No", "The regular selling price."),
        ("Sale Price", "No", "A temporary price below the Normal Price. Blank leaves the current sale as it is."),
        ("Elite Price", "No", "The price ELITE members pay."),
        ("Margin % columns", "No", "Calculated by the sheet. Ignored on import."),
        ("Sale Start / Sale End", "No", "The days the Sale Price applies (both included). Times are UTC. A blank date keeps the current one; to leave a side open, name it in ClearFields."),
        ("SKU", "Yes", "The variant's SKU. A blank price cell means 'leave that price as it is'."),
        ("Compare-at Price", "No", "The old price shown struck through next to the selling price."),
        ("ClearFields", "No", "What to empty, separated by ';': Sale Price (ends the sale), Sale Start, Sale End, Elite Price, Compare-at Price or Cost Price."),
    ];

    private static readonly (string, string, string)[] StockNotes =
    [
        ("SKU", "Yes", "The variant's SKU."),
        ("ProductName", "No", "For your reference only."),
        ("EntryMode", "No", "PerLine: every line of StockData is one code. WholeEntry: the whole cell is one code (e.g. a multi-line account). Blank means PerLine."),
        ("StockData", "Yes", "The code(s)."),
        ("InternalNote", "No", "A note kept with the codes. Never shown to customers."),
    ];
}
