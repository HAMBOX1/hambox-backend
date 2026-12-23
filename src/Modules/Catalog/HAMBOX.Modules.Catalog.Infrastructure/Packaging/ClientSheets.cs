using System.Globalization;
using HAMBOX.Modules.Catalog.Application.Features.ImportExport;
using HAMBOX.Modules.Catalog.Domain.Enums;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Catalog.Infrastructure.Packaging;

/// <summary>
/// Reads the client's five sheet layouts (HX_Categories, HX_Products, HX_Pricing, HX_Stock) into the shared
/// <see cref="ParsedCatalogPackage"/> shape. A sheet is told apart from the older layouts by one header only the client's
/// has (<c>CategoryKey</c>, <c>RecordType</c>, <c>StockData</c>), so older files keep importing.
/// </summary>
internal static partial class ClientSheets
{
    private static readonly char[] ListSeparators = [';', '|', ','];

    private static readonly string[] CategoryOnlyHeaders = ["Status", "CategoryType", "ParentCategoryKey", "FilterGroups", "ExcludedFilterGroups", "DescriptionEN", "DescriptionAR", "ClearFields"];

    /// <summary>
    /// A sheet cut down to a few columns (Slug and Status, say) may have lost its CategoryKey. Any other column the older layout never
    /// had tells them apart, unless a column only the older one has is there too.
    /// </summary>
    public static bool IsCategorySheet(List<Dictionary<string, string>> rows) =>
        rows.Count > 0 && (rows[0].ContainsKey("CategoryKey")
            || (!rows[0].ContainsKey("IsActive") && !rows[0].ContainsKey("ParentSlug") && CategoryOnlyHeaders.Any(rows[0].ContainsKey)));

    public static bool IsProductSheet(List<Dictionary<string, string>> rows) =>
        rows.Count > 0 && (rows[0].ContainsKey("RecordType") || rows[0].ContainsKey("ParentSKU"));

    public static bool IsStockSheet(List<Dictionary<string, string>> rows) => rows.Count > 0 && rows[0].ContainsKey("StockData");

    /// <summary>
    /// The filled columns of a client sheet that nothing reads. Without a word about them a price typed in the Products sheet
    /// looks imported when it never was. The older layouts are left alone: they always carried columns of their own.
    /// </summary>
    public static IReadOnlyList<string> UnusedColumns(CatalogImportEntityType type, List<Dictionary<string, string>> rows)
    {
        string[]? known = type switch
        {
            CatalogImportEntityType.Categories when IsCategorySheet(rows) => [.. ClientSheetsWriter.CategoryHeaders, "ClearFields", "ParentSlug"],
            CatalogImportEntityType.Products when IsProductSheet(rows) => [.. ClientSheetsWriter.ProductHeaders, "CategorySlug"],
            CatalogImportEntityType.Collections when rows.Count > 0 && rows[0].ContainsKey("Key") => [.. ClientSheetsWriter.InternalCategoryHeaders, "ParentName"],
            CatalogImportEntityType.FilterLists => ClientSheetsWriter.FilterListHeaders,
            CatalogImportEntityType.Pricing => [.. ClientSheetsWriter.PricingHeaders, "CostPrice", "NormalPrice", "SalePrice", "ElitePrice", "ComparePrice"],
            CatalogImportEntityType.Codes when IsStockSheet(rows) => ClientSheetsWriter.StockHeaders,
            _ => null,
        };
        if (known is null)
        {
            return [];
        }

        var unused = rows.SelectMany(r => r).Where(c => c.Value.Length > 0 && c.Key != CatalogImportParser.RowKey).Select(c => c.Key)
            .Distinct(StringComparer.OrdinalIgnoreCase).Except(known, StringComparer.OrdinalIgnoreCase).ToList();
        if (unused.Count == 0)
        {
            return [];
        }

        var prices = type == CatalogImportEntityType.Products
            && unused.Exists(c => c.Contains("price", StringComparison.OrdinalIgnoreCase) || c.Contains("cost", StringComparison.OrdinalIgnoreCase));
        return
        [
            Say($"These columns are not used by this sheet, so their values are ignored: {string.Join(", ", unused)}.", $"هذه الأعمدة غير مستخدمة في هذا الشيت، لذلك يتم تجاهل قيمها: {string.Join(", ", unused)}.")
            + (prices ? Say(" Prices are imported from the Pricing sheet.", " الأسعار تُستورد من شيت Pricing.") : string.Empty),
        ];
    }

    private static string Get(Dictionary<string, string> row, params string[] keys) =>
        keys.Select(k => row.GetValueOrDefault(k, string.Empty)).FirstOrDefault(v => v.Length > 0) ?? string.Empty;

    private static List<string> List(string value) =>
        value.Split(ListSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // ---------- Categories ----------

    /// <summary>
    /// A Public row is a storefront category; an Internal row is one of our internal (admin-only) categories, which the system
    /// calls collections: they are never shown to customers and a product can be filed under any number of them.
    /// </summary>
    public static (List<ParsedCategoryRow> Categories, List<ParsedCollectionRow> Collections) Categories(List<Dictionary<string, string>> rows)
    {
        static bool IsInternal(Dictionary<string, string> r) => Get(r, "CategoryType").Equals("Internal", StringComparison.OrdinalIgnoreCase);

        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var slugs = rows.Select(r => Get(r, "Slug")).ToList();
        foreach (var slug in slugs.Where(s => s.Length > 0))
        {
            taken.Add(slug);
        }

        var keyToSlug = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var keyToName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < rows.Count; i++)
        {
            if (!IsInternal(rows[i]) && slugs[i].Length == 0 && Get(rows[i], "NameEN").Length > 0)
            {
                slugs[i] = CatalogSlug.Unique(Get(rows[i], "NameEN"), null, taken);
            }

            var key = Get(rows[i], "CategoryKey");
            if (!IsInternal(rows[i]) && slugs[i].Length == 0)
            {
                slugs[i] = key; // a row with neither slug nor name can only mean the existing category our export keyed by its slug
            }

            if (key.Length > 0)
            {
                keyToSlug[key] = slugs[i];
                keyToName[key] = Get(rows[i], "NameEN");
            }
        }

        var collections = rows
            .Where(IsInternal)
            .Select((r, i) =>
            {
                var parent = Get(r, "ParentCategoryKey");
                return new ParsedCollectionRow(
                    CatalogImportParser.RowNumber(r, i), Get(r, "NameEN"), CatalogImportParser.NullIfEmpty(Get(r, "DescriptionEN")), null, null,
                    parent.Length == 0 ? null : keyToName.GetValueOrDefault(parent, parent),
                    OptionalInt(Get(r, "SortOrder")),
                    CatalogImportParser.NullIfEmpty(Get(r, "CategoryKey")),
                    CatalogImportParser.NullIfEmpty(parent),
                    List(Get(r, "ClearFields")),
                    CatalogImportParser.SortOrderProblem(Get(r, "SortOrder")));
            })
            .ToList();

        var categories = rows.Select((r, i) => (r, i)).Where(x => !IsInternal(x.r)).Select(x =>
        {
            var (r, i) = x;
            var status = CatalogImportParser.NullIfEmpty(Get(r, "Status"));
            var parent = Get(r, "ParentCategoryKey");
            return new ParsedCategoryRow(
                CatalogImportParser.RowNumber(r, i),
                slugs[i],
                Get(r, "NameEN"),
                CatalogImportParser.NullIfEmpty(Get(r, "NameAR")),
                parent.Length == 0 ? null : keyToSlug.GetValueOrDefault(parent, parent),
                status?.Equals("Active", StringComparison.OrdinalIgnoreCase),
                OptionalInt(Get(r, "SortOrder")),
                status,
                CatalogImportParser.NullIfEmpty(Get(r, "DescriptionEN")),
                CatalogImportParser.NullIfEmpty(Get(r, "DescriptionAR")),
                List(Get(r, "FilterGroups")),
                List(Get(r, "ExcludedFilterGroups")),
                List(Get(r, "ClearFields")),
                CatalogImportParser.SortOrderProblem(Get(r, "SortOrder")));
        }).ToList();

        return (categories, collections);
    }

    // ---------- Products (parents and variants in one sheet) ----------

    public static (List<ParsedProductRow> Products, List<ParsedOptionGroupRow> Groups, List<ParsedOptionRow> Options, List<ParsedVariantRow> Variants)
        Products(List<Dictionary<string, string>> rows)
    {
        static bool IsVariant(Dictionary<string, string> r) =>
            Get(r, "RecordType").Equals("Variant", StringComparison.OrdinalIgnoreCase)
            || (Get(r, "RecordType").Length == 0 && Get(r, "ParentSKU").Length > 0);

        var products = new List<ParsedProductRow>();
        var groups = new List<ParsedOptionGroupRow>();
        var options = new List<ParsedOptionRow>();
        var variants = new List<ParsedVariantRow>();
        var parentInfo = new Dictionary<string, (string Name, List<string> Groups)>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (IsVariant(r))
            {
                continue;
            }

            var name = Get(r, "NameEN");
            var sku = Get(r, "SKU");
            var key = sku.Length > 0 ? sku : name;
            var groupNames = List(Get(r, "VariantGroups"));
            var rules = GroupRules(Get(r, "GroupRules"));
            parentInfo[key] = (name, groupNames);
            var rowNumber = CatalogImportParser.RowNumber(r, i);
            products.Add(new ParsedProductRow(
                rowNumber, key, name,
                CatalogImportParser.NullIfEmpty(Get(r, "NameAR")),
                CatalogImportParser.NullIfEmpty(Get(r, "DescriptionEN")),
                CatalogImportParser.NullIfEmpty(Get(r, "DescriptionAR")),
                null, Get(r, "PrimaryCategory"), CatalogImportParser.NullIfEmpty(Get(r, "Status")), null, [],
                List(Get(r, "AdditionalCategories")), List(Get(r, "InternalCategories")),
                CatalogImportParser.NullIfEmpty(Get(r, "AdditionalDescriptionEN")),
                CatalogImportParser.NullIfEmpty(Get(r, "AdditionalDescriptionAR")),
                CatalogImportParser.NullIfEmpty(Get(r, "MainImageRef")),
                CatalogImportParser.NullIfEmpty(sku),
                OptionalInt(Get(r, "SortOrder")),
                ParseOperation(Get(r, "Operation")),
                true,
                List(Get(r, "ClearFields")),
                CatalogImportParser.UnknownOperation(Get(r, "Operation")),
                Limits(r)));
            for (var g = 0; g < groupNames.Count; g++)
            {
                // One group name may stand for several conditional groups, one under each option that reveals it.
                foreach (var rule in rules[groupNames[g]].DefaultIfEmpty())
                {
                    groups.Add(new ParsedOptionGroupRow(
                        key, groupNames[g], rule?.DisplayName ?? groupNames[g], rule?.ParentKey, rule is null ? g : null,
                        rule?.IsRequired ?? true, rowNumber, null, rule?.ParentKey is not null, rule is null));
                }
            }
        }

        var seenOptions = new HashSet<(string, string, string)>();
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (!IsVariant(r))
            {
                continue;
            }

            var parentKey = Get(r, "ParentSKU");
            parentInfo.TryGetValue(parentKey, out var parent);
            var rowNumber = CatalogImportParser.RowNumber(r, i);
            var chosen = VariantOptions(r, parent.Name ?? string.Empty, parent.Groups ?? []);
            foreach (var (group, value) in chosen)
            {
                if (seenOptions.Add((parentKey.ToUpperInvariant(), group.ToUpperInvariant(), value.ToUpperInvariant())))
                {
                    options.Add(new ParsedOptionRow(parentKey, group, value, value, options.Count, rowNumber, null, true));
                }
            }

            variants.Add(new ParsedVariantRow(
                rowNumber,
                CatalogImportParser.NullIfEmpty(Get(r, "SKU")),
                parentKey,
                null, null,
                CatalogImportParser.NullIfEmpty(Get(r, "Status")),
                null, null,
                chosen.Select(c => c.Value).ToList(),
                CatalogImportParser.NullIfEmpty(Get(r, "AdditionalDescriptionEN")),
                ParseOperation(Get(r, "Operation")),
                Flag(Get(r, "ReplaceOptions")),
                OptionalInt(Get(r, "SortOrder")),
                chosen.Select(c => new KeyValuePair<string, string>(c.Group, c.Value)).ToList(),
                List(Get(r, "ClearFields")),
                CatalogImportParser.UnknownOperation(Get(r, "Operation")),
                new ParsedVariantContent(
                    CatalogImportParser.NullIfEmpty(Get(r, "NameEN")),
                    CatalogImportParser.NullIfEmpty(Get(r, "NameAR")),
                    CatalogImportParser.NullIfEmpty(Get(r, "DescriptionEN")),
                    CatalogImportParser.NullIfEmpty(Get(r, "DescriptionAR")),
                    CatalogImportParser.NullIfEmpty(Get(r, "AdditionalDescriptionAR")),
                    CatalogImportParser.NullIfEmpty(Get(r, "PrimaryCategory")),
                    OwnList(Get(r, "AdditionalCategories")),
                    OwnList(Get(r, "InternalCategories")),
                    CatalogImportParser.NullIfEmpty(Get(r, "MainImageRef")),
                    List(Get(r, "OwnFields"))),
                Limits(r)));
        }

        return (products, groups, options, variants);
    }

    private static ParsedLimits? Limits(Dictionary<string, string> r) =>
        ParsedLimits.Read(Get(r, "MaxPerOrder"), Get(r, "MaxPerDay"), Get(r, "ManualReview"), Get(r, "EliteExempt"));

    /// <summary>A variant's own list: blank leaves it as it is, and "(none)" empties it.</summary>
    private static List<string>? OwnList(string value) =>
        value.Length == 0 ? null : value.Equals(ParsedVariantContent.None, StringComparison.OrdinalIgnoreCase) ? [] : List(value);

    private sealed record GroupRule(string DisplayName, bool IsRequired, string? ParentKey);

    private static ILookup<string, GroupRule> GroupRules(string value)
    {
        var result = new List<(string Group, GroupRule Rule)>();
        foreach (var part in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pieces = part.Split(':', 4, StringSplitOptions.TrimEntries);
            if (pieces.Length < 2)
            {
                continue;
            }

            var required = pieces.Length < 3 || !pieces[2].Equals("Optional", StringComparison.OrdinalIgnoreCase);
            var parent = pieces.Length > 3 && pieces[3].Length > 0 ? pieces[3] : null;
            result.Add((pieces[0], new GroupRule(pieces[1].Length > 0 ? pieces[1] : pieces[0], required, parent)));
        }

        return result.ToLookup(r => r.Group, r => r.Rule, StringComparer.OrdinalIgnoreCase);
    }

    private static CatalogImportOperation ParseOperation(string value) =>
        Enum.TryParse<CatalogImportOperation>(value, ignoreCase: true, out var operation) ? operation : CatalogImportOperation.Auto;

    private static bool Flag(string value) =>
        value.Equals("yes", StringComparison.OrdinalIgnoreCase)
        || value.Equals("true", StringComparison.OrdinalIgnoreCase)
        || value.Equals("1", StringComparison.OrdinalIgnoreCase)
        || value.Equals("replace", StringComparison.OrdinalIgnoreCase);

    private static int? OptionalInt(string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    /// <summary>
    /// The option a variant row picks in each of its parent's groups. The optional <c>VariantOptions</c> column
    /// ("Duration=1 Month; Region=US", written by our own export) wins; otherwise the values are read from the end of the
    /// variant's name ("Parent - 1 Month - US"), which only works when there is exactly one value per group.
    /// </summary>
    private static List<(string Group, string Value)> VariantOptions(Dictionary<string, string> row, string parentName, List<string> groupNames)
    {
        var explicitOptions = Get(row, "VariantOptions");
        if (explicitOptions.Length > 0)
        {
            var seen = new HashSet<(string Group, string Value)>();
            return explicitOptions.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(pair => pair.Split('=', 2, StringSplitOptions.TrimEntries))
                .Where(p => p.Length == 2 && p[0].Length > 0 && p[1].Length > 0)
                .Select(p => (Group: p[0], Value: p[1]))
                .Where(p => seen.Add((p.Group.ToUpperInvariant(), p.Value.ToUpperInvariant())))
                .ToList();
        }

        var name = Get(row, "NameEN");
        var suffix = parentName.Length > 0 && name.StartsWith(parentName + " - ", StringComparison.OrdinalIgnoreCase)
            ? name[(parentName.Length + 3)..]
            : name.Contains(" - ") ? name[(name.IndexOf(" - ", StringComparison.Ordinal) + 3)..] : string.Empty;
        var values = suffix.Split(" - ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return values.Length == groupNames.Count && values.Length > 0
            ? groupNames.Zip(values, (g, v) => (g, v)).ToList()
            : [];
    }

    // ---------- Filter Lists ----------

    public static List<ParsedFilterListRow> FilterLists(List<Dictionary<string, string>> rows) => rows.Select((r, i) =>
    {
        var errors = new List<string>();
        var operationText = Get(r, "Operation");
        var operation = FilterListOperation.Set;
        if (operationText.Length > 0 && (int.TryParse(operationText, out _) || !Enum.TryParse(operationText, ignoreCase: true, out operation)))
        {
            errors.Add(Say($"Operation '{operationText}' is not known. Leave it blank, or use Remove, Exclude, Replace or Inherit.", $"العملية «{operationText}» غير معروفة. اتركها فارغة، أو استخدم Remove أو Exclude أو Replace أو Inherit."));
        }

        var visible = Get(r, "Visible");
        var isVisible = CatalogImportText.YesNo(visible);
        if (visible.Length > 0 && isVisible is null)
        {
            errors.Add(Say($"Visible must be yes or no, not '{visible}'.", $"يجب أن يكون Visible إما yes أو no، وليس «{visible}»."));
        }

        var searchBox = Get(r, "SearchBox");
        var isSearchable = CatalogImportText.YesNo(searchBox);
        if (searchBox.Length > 0 && isSearchable is null)
        {
            errors.Add(Say($"SearchBox must be yes or no, not '{searchBox}'.", $"يجب أن يكون SearchBox إما yes أو no، وليس «{searchBox}»."));
        }

        var sortOrder = OptionalInt(Get(r, "SortOrder"));
        if (CatalogImportParser.SortOrderProblem(Get(r, "SortOrder")) is { } problem)
        {
            errors.Add(problem);
        }
        else if (sortOrder < 1)
        {
            errors.Add(Say("SortOrder starts at 1.", "عمود SortOrder يبدأ من 1."));
        }

        // Option values may hold commas and semicolons, so only | separates them.
        var values = Get(r, "ShowWhenValues").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new ParsedFilterListRow(
            CatalogImportParser.RowNumber(r, i), Get(r, "CategorySlug"), CatalogImportParser.NullIfEmpty(Get(r, "FilterKey")), operation, sortOrder, isVisible,
            CatalogImportParser.NullIfEmpty(Get(r, "NameEN")), CatalogImportParser.NullIfEmpty(Get(r, "NameAR")),
            CatalogImportParser.NullIfEmpty(Get(r, "ShowWhenFilter")), values.Length == 0 ? null : values,
            List(Get(r, "ClearFields")), errors, isSearchable);
    }).ToList();

    // ---------- Pricing ----------

    private static readonly string[] AmountColumns =
        ["Cost Price", "CostPrice", "Normal Price", "NormalPrice", "Sale Price", "SalePrice", "Elite Price", "ElitePrice", "Compare-at Price", "ComparePrice"];

    private static readonly string[] PriceColumns = [.. AmountColumns, "Sale Start", "Sale End"];

    [System.Text.RegularExpressions.GeneratedRegex(@"^-?\d{1,3}(,\d{3})+(\.\d+)?$")]
    private static partial System.Text.RegularExpressions.Regex Thousands();

    public static List<ParsedPriceRow> Pricing(List<Dictionary<string, string>> rows) =>
        rows.Select((r, i) => (r, i))
            .Where(x => Get(x.r, "SKU").Length > 0 || PriceColumns.Any(c => Get(x.r, c).Length > 0))
            .Select(x =>
            {
                var r = x.r;
                var error = new List<string>();

                decimal? Amount(params string[] keys)
                {
                    var text = Get(r, keys);
                    if (text.Length == 0)
                    {
                        return null;
                    }

                    // "12,5" must not become 125: a comma is only read between thousands.
                    if ((!text.Contains(',') || Thousands().IsMatch(text)) && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
                    {
                        return value;
                    }

                    error.Add(Say($"'{text}' is not a number.", $"«{text}» ليس رقمًا."));
                    return null;
                }

                DateTimeOffset? When(string key)
                {
                    var text = Get(r, key);
                    if (text.Length == 0)
                    {
                        return null;
                    }

                    if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value))
                    {
                        return value;
                    }

                    error.Add(Say($"{key} '{text}' is not a date.", $"قيمة {key} «{text}» ليست تاريخًا."));
                    return null;
                }

                var currency = Get(r, "Currency").ToUpperInvariant();
                var hasAmount = AmountColumns.Any(c => Get(r, c).Length > 0);
                if (Get(r, "SKU").Length == 0)
                {
                    error.Add(Say("This row has prices but no SKU, so there is no variant to give them to.", "هذا الصف به أسعار بلا كود SKU، لذلك لا يُعرف أي خيار تخصه."));
                }

                return new ParsedPriceRow(
                    CatalogImportParser.RowNumber(r, x.i), Get(r, "SKU"), currency.Length == 0 && !hasAmount ? "USD" : currency,
                    Amount("Cost Price", "CostPrice"), Amount("Normal Price", "NormalPrice"), Amount("Sale Price", "SalePrice"),
                    Amount("Elite Price", "ElitePrice"), When("Sale Start"), When("Sale End") is { } end ? CatalogSaleWindow.ReadEnd(end) : null,
                    error.Count == 0 ? null : string.Join(' ', error), null, Amount("Compare-at Price", "ComparePrice"), List(Get(r, "ClearFields")));
            })
            .ToList();

    // ---------- Stock ----------

    public static List<ParsedCodeRow> Stock(List<Dictionary<string, string>> rows)
    {
        var codes = new List<ParsedCodeRow>();
        foreach (var r in rows)
        {
            var sku = Get(r, "SKU");
            var data = Get(r, "StockData");
            if (sku.Length == 0 && data.Length == 0)
            {
                continue;
            }

            var note = CatalogImportParser.NullIfEmpty(Get(r, "InternalNote"));
            var lines = Get(r, "EntryMode").Equals("WholeEntry", StringComparison.OrdinalIgnoreCase)
                ? [data.Trim()]
                : data.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var line in lines)
            {
                codes.Add(new ParsedCodeRow(codes.Count + 1, sku, line, null, null, null, "USD", null, null, note));
            }
        }

        return codes;
    }
}
