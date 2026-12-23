using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.Products;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using Microsoft.EntityFrameworkCore;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Catalog.Application.Features.ImportExport;

/// <summary>One parsed row plus the outcome of matching it against the destination database.</summary>
public sealed record CatalogImportPlanRow<TRow>(
    TRow Row,
    CatalogImportRowStatus Status,
    Guid? ExistingId,
    IReadOnlyList<string> Errors,
    IReadOnlyList<CatalogImportFieldIssue> FieldIssues,
    IReadOnlyList<CatalogImportChange>? Changes = null);

/// <summary>
/// The full New/Updated/Duplicate/Invalid decision for every row in a package, computed once and
/// shared by both <c>ValidateCatalogImportQueryHandler</c> (read-only report) and the Execute job
/// handler (which applies the chosen <see cref="CatalogDuplicateStrategy"/> on top of this same
/// plan) — so what Validate shows the admin is exactly what Execute acts on.
/// </summary>
public sealed record CatalogImportPlan(
    IReadOnlyList<CatalogImportPlanRow<ParsedCategoryRow>> Categories,
    IReadOnlyList<CatalogImportPlanRow<ParsedCollectionRow>> Collections,
    IReadOnlyList<CatalogImportPlanRow<ParsedProductRow>> Products,
    IReadOnlyList<CatalogImportPlanRow<ParsedVariantRow>> Variants,
    IReadOnlyList<CatalogImportPlanRow<ParsedCodeRow>> Codes,
    IReadOnlyList<CatalogImportPlanRow<ParsedOptionGroupRow>> OptionGroups,
    IReadOnlyList<CatalogImportPlanRow<ParsedOptionRow>> Options,
    IReadOnlyList<CatalogImportPlanRow<ParsedSupplierMappingRow>> SupplierMappings,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<CatalogImportPlanRow<ParsedPriceRow>>? Prices = null,
    FilterListPlan? FilterLists = null);

/// <summary>
/// Duplicate-detection keys: Category by <c>Slug</c>, Product by its parent SKU (or, without one, case-insensitive
/// (<c>CategorySlug</c>, <c>NameEn</c>)), Variant by <c>Sku</c>, Code by <c>CodeHash</c> — see
/// <see cref="CatalogDedupeKeys"/>. "Updated" vs. "Duplicate" is decided by comparing the row's
/// other fields against the existing record: identical → Duplicate (a true no-op), any difference
/// → Updated (this row would change something once a strategy other than Skip is applied).
/// </summary>
public static partial class CatalogImportMatcher
{
    private static readonly HashSet<string> CategoryStatuses = new(["Draft", "Active", "Inactive"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The currencies a price sheet may be written in (the platform's supported display currencies).</summary>
    public static readonly string[] PriceCurrencies = ["USD", "EUR", "EGP", "SAR"];

    /// <summary>Matches the Product.NameEn/NameAr column length.</summary>
    private const int ProductNameMaxLength = 200;

    private const int CategoryNameMaxLength = 200;
    private const int CategoryDescriptionArMaxLength = 2000;

    /// <summary>Sanity ceiling for the legacy initial StockQuantity column.</summary>
    private const int ProductStockMaxQuantity = 1_000_000;

    public static async Task<CatalogImportPlan> BuildPlanAsync(
        ParsedCatalogPackage package, ICatalogDbContext db, CatalogSkuStrategy skuStrategy, CancellationToken cancellationToken,
        CatalogImportMode mode = CatalogImportMode.Upsert,
        CatalogDuplicateStrategy strategy = CatalogDuplicateStrategy.Update,
        IReadOnlyList<CatalogImportRowOverride>? rowOverrides = null,
        CatalogPriceContext? pricing = null)
    {
        var warnings = new List<string>(package.Warnings);

        // ---------- Categories ----------
        var existingCategories = await db.Categories.AsNoTracking()
            .Select(c => new { c.Id, c.Slug, c.NameEn, c.NameAr, c.IsActive, c.SortOrder, c.IsDraft, c.DescriptionHtml, c.DescriptionAr, c.ParentId })
            .ToListAsync(cancellationToken);
        var existingCategoryBySlug = existingCategories
            .ToDictionary(c => c.Slug, StringComparer.OrdinalIgnoreCase);
        var packageCategorySlugs = package.Categories
            .Select(c => c.Slug)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        bool CategoryExists(string slug) => existingCategoryBySlug.ContainsKey(slug) || packageCategorySlugs.Contains(slug);

        var categorySlugById = existingCategories.ToDictionary(c => c.Id, c => c.Slug);
        var existingProducts = await LoadProductsAsync(db, categorySlugById, cancellationToken);

        // A category nobody has heard of is reported on the product's row, never created behind the admin's back. The one
        // exception is the "Uncategorized" home of a new product whose category cell is blank (which is a warning).
        bool IsCopy(ParsedProductRow p) =>
            p.Operation == CatalogImportOperation.Auto
            && ((rowOverrides ?? []).LastOrDefault(o => o.EntityType == "Product" && o.RowNumber == p.RowNumber)?.Strategy ?? strategy) == CatalogDuplicateStrategy.Rename;
        var autoCreatedCategoryRows = new List<ParsedCategoryRow>();
        if (!CategoryExists(CatalogImportLookupResolver.DefaultCategorySlug)
            && package.Products.Any(p => string.IsNullOrWhiteSpace(p.CategorySlug)
                && (existingProducts.Match(p) is null || IsCopy(p))))
        {
            autoCreatedCategoryRows.Add(new ParsedCategoryRow(0, CatalogImportLookupResolver.DefaultCategorySlug, "Uncategorized", "غير مصنف", null, false, 0));
            packageCategorySlugs.Add(CatalogImportLookupResolver.DefaultCategorySlug);
        }

        var deletedCategorySlugs = (await db.Categories.IgnoreQueryFilters().AsNoTracking()
                .Where(c => c.IsDeleted).Select(c => c.Slug).ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var categoryNames = existingCategories.ToLookup(c => c.NameEn, StringComparer.OrdinalIgnoreCase);
        string? CategoryProblem(string value) =>
            CategoryExists(value) ? null
            : categoryNames[value].Skip(1).Any() ? Say($"Category '{value}' is the name of more than one category. Use its slug or its full path (Parent > {value}).", $"«{value}» اسم لأكثر من فئة. استخدم الـ slug أو المسار الكامل (Parent > {value}).")
            : Say($"Category '{value}' was not found.", $"الفئة «{value}» غير موجودة.");

        // Where each category ends up hanging, to refuse a loop before it is saved.
        var parentAfter = existingCategories.ToDictionary(
            c => c.Slug, c => c.ParentId is { } parentId ? categorySlugById.GetValueOrDefault(parentId) : null, StringComparer.OrdinalIgnoreCase);
        foreach (var row in package.Categories.Where(r => !string.IsNullOrWhiteSpace(r.Slug)))
        {
            if (!string.IsNullOrWhiteSpace(row.ParentSlug))
            {
                parentAfter[row.Slug] = row.ParentSlug;
            }
            else if (CatalogImportText.Names(row.ClearFields, "ParentCategoryKey", "ParentSlug"))
            {
                parentAfter[row.Slug] = null;
            }
        }

        bool IsInLoop(string slug)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var current = slug; current is not null; current = parentAfter.GetValueOrDefault(current))
            {
                if (!seen.Add(current))
                {
                    return true;
                }
            }

            return false;
        }

        var filters = await FilterPlannerAsync(
            db, package.Categories, existingCategories.ToDictionary(c => c.Slug, c => (c.Id, c.ParentId), StringComparer.OrdinalIgnoreCase),
            parentAfter, warnings, cancellationToken);

        var slugsInFile = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var categoryRows = new List<CatalogImportPlanRow<ParsedCategoryRow>>();
        foreach (var row in package.Categories.Concat(autoCreatedCategoryRows))
        {
            var errors = new List<string>();
            var fieldIssues = new List<CatalogImportFieldIssue>();
            if (string.IsNullOrWhiteSpace(row.Slug))
            {
                errors.Add(Say("Slug is required.", "الـ slug مطلوب."));
            }

            var known = !string.IsNullOrWhiteSpace(row.Slug) && existingCategoryBySlug.ContainsKey(row.Slug);
            if (string.IsNullOrWhiteSpace(row.NameEn) && !known)
            {
                errors.Add(Say("NameEn is required.", "الاسم الإنجليزي (NameEN) مطلوب."));
            }

            if (row.ParseError is not null)
            {
                errors.Add(row.ParseError);
            }

            TooLong(errors, "NameEN", row.NameEn, CategoryNameMaxLength);
            TooLong(errors, "NameAR", row.NameAr, CategoryNameMaxLength);
            TooLong(errors, "Slug", row.Slug, CategoryNameMaxLength);
            TooLong(errors, "DescriptionAR", row.DescriptionAr, CategoryDescriptionArMaxLength);
            if (!string.IsNullOrWhiteSpace(row.Slug) && !slugsInFile.Add(row.Slug))
            {
                errors.Add(Say($"Slug '{row.Slug}' appears more than once in the file.", $"الـ slug «{row.Slug}» مكرر في الملف."));
            }

            if (!known && deletedCategorySlugs.Contains(row.Slug))
            {
                errors.Add(Say($"Slug '{row.Slug}' belongs to a deleted category. Restore that category, or use another slug.", $"الـ slug «{row.Slug}» لفئة محذوفة. استعد الفئة، أو استخدم slug آخر."));
                fieldIssues.Add(new("Slug", row.Slug, "DeletedSlug"));
            }

            ModeProblem(errors, mode, known, Say($"Category '{row.Slug}'", $"الفئة «{row.Slug}»"));
            if (!string.IsNullOrWhiteSpace(row.Status) && !CategoryStatuses.Contains(row.Status))
            {
                errors.Add(Say("Status must be Draft, Active or Inactive.", "يجب أن تكون الحالة Draft أو Active أو Inactive."));
            }

            if (!string.IsNullOrWhiteSpace(row.ParentSlug) && !CategoryExists(row.ParentSlug))
            {
                errors.Add(Say($"Parent category '{row.ParentSlug}' was not found.", $"الفئة الأم «{row.ParentSlug}» غير موجودة."));
                fieldIssues.Add(new("ParentSlug", row.ParentSlug, "UnknownCategory"));
            }
            else if (!string.IsNullOrWhiteSpace(row.Slug) && IsInLoop(row.Slug))
            {
                errors.Add(Say($"Parent category '{row.ParentSlug}' is under '{row.Slug}' itself, which would make a loop.", $"الفئة الأم «{row.ParentSlug}» موجودة تحت «{row.Slug}» نفسها، وهذا غير ممكن."));
            }

            if (errors.Count > 0)
            {
                categoryRows.Add(new(row, CatalogImportRowStatus.Invalid, null, errors, fieldIssues));
                continue;
            }

            var filterList = filters.Plan(row);
            if (existingCategoryBySlug.TryGetValue(row.Slug, out var existing))
            {
                var changes = new List<CatalogImportChange>();
                Changed(changes, "NameEn", existing.NameEn, NullIfBlank(row.NameEn));
                Changed(changes, "NameAr", existing.NameAr, row.NameAr);
                Changed(changes, "Status", existing.IsDraft ? "Draft" : existing.IsActive ? "Active" : "Inactive", CategoryStatus(row), ignoreCase: true);
                Changed(changes, "SortOrder", existing.SortOrder.ToString(), row.SortOrder?.ToString());
                Changed(changes, "DescriptionAr", existing.DescriptionAr, row.DescriptionAr);
                if (row.DescriptionEn is not null && !CatalogImportText.SameHtml(existing.DescriptionHtml, row.DescriptionEn))
                {
                    changes.Add(new("DescriptionEn", existing.DescriptionHtml, row.DescriptionEn));
                }

                var parentBefore = existing.ParentId is { } oldParent ? categorySlugById.GetValueOrDefault(oldParent) : null;
                if (!string.Equals(parentBefore, parentAfter.GetValueOrDefault(row.Slug), StringComparison.OrdinalIgnoreCase))
                {
                    changes.Add(new("Parent", parentBefore, parentAfter.GetValueOrDefault(row.Slug)));
                }

                if (filterList.After is { } shown)
                {
                    changes.Add(new("FilterGroups", string.Join("; ", filterList.Before), string.Join("; ", shown)));
                }

                if (CatalogImportText.Names(row.ClearFields, "DescriptionEN") && existing.DescriptionHtml is not null)
                {
                    changes.Add(new("DescriptionEn", existing.DescriptionHtml, null));
                }

                if (CatalogImportText.Names(row.ClearFields, "DescriptionAR") && existing.DescriptionAr is not null)
                {
                    changes.Add(new("DescriptionAr", existing.DescriptionAr, null));
                }

                categoryRows.Add(new(row with { FilterList = filterList.List }, StatusOf(true, changes), existing.Id, [], [], changes));
            }
            else
            {
                categoryRows.Add(new(row with { FilterList = filterList.List }, CatalogImportRowStatus.New, null, [], []));
            }
        }

        // ---------- Internal categories (collections) ----------
        var existingCollections = await db.ProductCollections.AsNoTracking()
            .Select(c => new ExistingCollection(c.Id, c.Name, c.Description, c.Color, c.Icon, c.ParentId, c.SortOrder))
            .ToListAsync(cancellationToken);
        var collectionIndex = new InternalCategoryIndex(existingCollections.Select(c => (c.Id, c.Name, c.ParentId)));
        var collectionMatcher = new InternalCategoryMatcher(collectionIndex, package.Collections);
        var collectionRows = PlanCollections(package.Collections, existingCollections, collectionMatcher, mode);
        var collectionTokens = collectionMatcher.Tokens();
        string? CollectionProblem(string name) => collectionTokens.Contains(name) ? null : collectionMatcher.Resolve(name).Problem;
        package = WithCollectionTokens(package, collectionMatcher);

        // ---------- Products, option groups, options and variants ----------
        var section = await PlanProductsAsync(
            package,
            package.Products,
            new PlanScope(db, existingProducts, categorySlugById, existingCollections.ToDictionary(c => c.Id, c => collectionIndex.Ref(c.Id)), CategoryProblem, CollectionProblem, skuStrategy, mode, warnings,
                strategy, (rowOverrides ?? []).GroupBy(o => (o.EntityType, o.RowNumber)).ToDictionary(g => g.Key, g => g.Last().Strategy)),
            cancellationToken);

        // ---------- Digital codes ----------
        var existingCodeHashes = await db.DigitalInventoryCodes.AsNoTracking()
            .Select(c => c.CodeHash)
            .ToListAsync(cancellationToken);
        var existingCodeHashSet = existingCodeHashes.ToHashSet(StringComparer.Ordinal);

        var codeRows = new List<CatalogImportPlanRow<ParsedCodeRow>>();
        var codeHashesInFile = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in package.Codes)
        {
            var errors = new List<string>();
            var fieldIssues = new List<CatalogImportFieldIssue>();
            if (string.IsNullOrWhiteSpace(row.Code))
            {
                errors.Add(Say("Code is required.", "الكود مطلوب."));
            }

            if (!section.VariantSkus.Contains(row.VariantSku))
            {
                errors.Add(Say($"Variant '{row.VariantSku}' was not found.", $"الخيار «{row.VariantSku}» غير موجود."));
                fieldIssues.Add(new("VariantSku", row.VariantSku, "UnknownVariant"));
            }

            if (row.Currency.Length != 3)
            {
                errors.Add(Say("Currency must be a 3-letter code.", "يجب أن تكون العملة رمزًا من 3 أحرف."));
            }

            if (row.PurchaseCost is < 0)
            {
                errors.Add(Say("PurchaseCost must not be negative.", "لا يمكن أن يكون PurchaseCost سالبًا."));
            }

            if (errors.Count > 0)
            {
                codeRows.Add(new(row, CatalogImportRowStatus.Invalid, null, errors, fieldIssues));
                continue;
            }

            var hash = DigitalInventoryCode.ComputeHash(row.Code);
            codeRows.Add(existingCodeHashSet.Contains(hash) || !codeHashesInFile.Add(hash)
                ? new(row, CatalogImportRowStatus.Duplicate, null, [], [])
                : new(row, CatalogImportRowStatus.New, null, [], []));
        }

        var priceRows = await PlanPricesAsync(db, package.Prices ?? [], pricing ?? new CatalogPriceContext(), warnings, cancellationToken);

        var filterLists = await FilterListPlanner.PlanAsync(db, package.FilterLists ?? [], warnings, cancellationToken);

        // ---------- Supplier mappings: lighter-touch pass-through ----------
        var supplierMappingRows = package.SupplierMappings.Select(row =>
            section.ProductExists(row.ProductImportKey)
                ? new CatalogImportPlanRow<ParsedSupplierMappingRow>(row, CatalogImportRowStatus.New, null, [], [])
                : new CatalogImportPlanRow<ParsedSupplierMappingRow>(
                    row, CatalogImportRowStatus.Invalid, null,
                    [Say($"Product '{row.ProductImportKey}' was not found.", $"المنتج «{row.ProductImportKey}» غير موجود.")],
                    [new CatalogImportFieldIssue("ProductImportKey", row.ProductImportKey, "UnknownProduct")]))
            .ToList();

        return new CatalogImportPlan(
            categoryRows, collectionRows, section.Products, section.Variants, codeRows, section.Groups, section.Options, supplierMappingRows, warnings, priceRows, filterLists);
    }

    public static CatalogImportValidationReport ToReport(
        Guid uploadId, Domain.Enums.CatalogPackageFormat format, CatalogImportEntityType entityType, CatalogImportPlan plan)
    {
        var rows = Lines(plan).Select(l => l.Result).ToList();
        var report = new CatalogImportValidationReport(
            uploadId,
            format,
            entityType,
            rows.Count(r => r.Status == CatalogImportRowStatus.New),
            rows.Count(r => r.Status == CatalogImportRowStatus.Updated),
            rows.Count(r => r.Status == CatalogImportRowStatus.Duplicate),
            rows.Count(r => r.Status == CatalogImportRowStatus.Invalid),
            plan.Warnings,
            rows,
            rows.Count(r => r.Status == CatalogImportRowStatus.Move),
            rows.Count(r => r.Status == CatalogImportRowStatus.Replace),
            rows.Count(r => r.Status == CatalogImportRowStatus.Skip),
            RemovedCount: rows.Count(r => r.Status == CatalogImportRowStatus.Removed));
        return report with { Fingerprint = CatalogImportPlanner.Fingerprint(report) };
    }

    /// <summary>
    /// Every row of the plan with its line in the report. <c>Derived</c> rows are option groups and values the parser read out of a
    /// product's or variant's own row, so they are not rows the admin wrote.
    /// </summary>
    public static IEnumerable<(object PlanRow, CatalogImportRowResult Result, bool Derived)> Lines(CatalogImportPlan plan)
    {
        IEnumerable<(object, CatalogImportRowResult, bool)> Of<TRow>(
            string entityType, IReadOnlyList<CatalogImportPlanRow<TRow>> rows, Func<TRow, int, int> number, Func<TRow, string> label, Func<TRow, bool>? derived = null) =>
            rows.Select((r, i) => ((object)r, ToRowResult(number(r.Row, i), entityType, label(r.Row), r), derived?.Invoke(r.Row) == true));

        return Of("Category", plan.Categories, (r, _) => r.RowNumber, r => r.Slug)
            .Concat(Of("Collection", plan.Collections, (r, _) => r.RowNumber, r => r.Name))
            .Concat(Of("Product", plan.Products, (r, _) => r.RowNumber, r => string.IsNullOrWhiteSpace(r.NameEn) ? r.ParentSku ?? string.Empty : r.NameEn))
            .Concat(Of("VariantGroup", plan.OptionGroups, (r, _) => r.RowNumber, r => r.Key, r => r.IsDerived))
            .Concat(Of("VariantOption", plan.Options, (r, _) => r.RowNumber, r => r.Value, r => r.IsDerived))
            .Concat(Of("Variant", plan.Variants, (r, _) => r.RowNumber, r => r.Sku ?? "(auto)"))
            .Concat(Of("Code", plan.Codes, (r, _) => r.RowNumber, r => MaskCode(r.Code)))
            .Concat(Of("SupplierMapping", plan.SupplierMappings, (_, i) => i + 1, r => r.ExternalProductId))
            .Concat(Of("Price", plan.Prices ?? [], (r, _) => r.RowNumber, r => r.Sku))
            .Concat(Of("FilterList", (plan.FilterLists ?? FilterListPlan.Empty).Rows, (r, _) => r.RowNumber, r => r.Label));
    }

    private static CatalogImportRowResult ToRowResult<TRow>(int rowNumber, string entityType, string label, CatalogImportPlanRow<TRow> planRow) =>
        new(rowNumber, entityType, label, planRow.Status, planRow.Errors, planRow.FieldIssues, planRow.Changes);

    private static string MaskCode(string code) =>
        code.Length <= 4 ? "****" : $"{code[..2]}****{code[^2..]}";

    public static string? CategoryStatus(ParsedCategoryRow row) =>
        NullIfBlank(row.Status) ?? row.IsActive switch { true => "Active", false => "Inactive", null => null };

    /// <summary>The planner for the file's filter columns. A file without categories skips reading the catalog's filters.</summary>
    private static async Task<CategoryFilterPlanner> FilterPlannerAsync(
        ICatalogDbContext db, IReadOnlyList<ParsedCategoryRow> rows, IReadOnlyDictionary<string, (Guid Id, Guid? ParentId)> existing,
        IReadOnlyDictionary<string, string?> parentAfter, List<string> warnings, CancellationToken cancellationToken)
    {
        var parentById = existing.Values.ToDictionary(c => c.Id, c => c.ParentId);
        List<CategoryFacetSetting> settings = [];
        List<string> keys = [];
        if (rows.Count > 0)
        {
            settings = await db.CategoryFacetSettings.AsNoTracking().ToListAsync(cancellationToken);
            keys = await db.ProductOptionGroups.AsNoTracking().Select(g => g.Key).Distinct().ToListAsync(cancellationToken);
            keys.AddRange(await db.FilterDefinitions.AsNoTracking().Select(d => d.Key).ToListAsync(cancellationToken));
        }

        return new(
            new CategoryFilterLists(settings, id => parentById.GetValueOrDefault(id)), existing, parentAfter,
            rows.Where(r => !string.IsNullOrWhiteSpace(r.Slug)).GroupBy(r => r.Slug, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase),
            keys, warnings);
    }
}
