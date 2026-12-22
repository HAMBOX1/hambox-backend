using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.Products;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using Microsoft.EntityFrameworkCore;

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
    IReadOnlyList<CatalogImportPlanRow<ParsedPriceRow>>? Prices = null);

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
        IReadOnlyList<CatalogImportRowOverride>? rowOverrides = null)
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
            : categoryNames[value].Skip(1).Any() ? $"Category '{value}' is the name of more than one category. Use its slug or its full path (Parent > {value})."
            : $"Category '{value}' was not found.";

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

        var slugsInFile = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var categoryRows = new List<CatalogImportPlanRow<ParsedCategoryRow>>();
        foreach (var row in package.Categories.Concat(autoCreatedCategoryRows))
        {
            var errors = new List<string>();
            var fieldIssues = new List<CatalogImportFieldIssue>();
            if (string.IsNullOrWhiteSpace(row.Slug))
            {
                errors.Add("Slug is required.");
            }

            var known = !string.IsNullOrWhiteSpace(row.Slug) && existingCategoryBySlug.ContainsKey(row.Slug);
            if (string.IsNullOrWhiteSpace(row.NameEn) && !known)
            {
                errors.Add("NameEn is required.");
            }

            TooLong(errors, "NameEN", row.NameEn, CategoryNameMaxLength);
            TooLong(errors, "NameAR", row.NameAr, CategoryNameMaxLength);
            TooLong(errors, "Slug", row.Slug, CategoryNameMaxLength);
            TooLong(errors, "DescriptionAR", row.DescriptionAr, CategoryDescriptionArMaxLength);
            if (!string.IsNullOrWhiteSpace(row.Slug) && !slugsInFile.Add(row.Slug))
            {
                errors.Add($"Slug '{row.Slug}' appears more than once in the file.");
            }

            if (!known && deletedCategorySlugs.Contains(row.Slug))
            {
                errors.Add($"Slug '{row.Slug}' belongs to a deleted category. Restore that category, or use another slug.");
                fieldIssues.Add(new("Slug", row.Slug, "DeletedSlug"));
            }

            ModeProblem(errors, mode, known, $"Category '{row.Slug}'");
            if (!string.IsNullOrWhiteSpace(row.Status) && !CategoryStatuses.Contains(row.Status))
            {
                errors.Add("Status must be Draft, Active or Inactive.");
            }

            if (!string.IsNullOrWhiteSpace(row.ParentSlug) && !CategoryExists(row.ParentSlug))
            {
                errors.Add($"Parent category '{row.ParentSlug}' was not found.");
                fieldIssues.Add(new("ParentSlug", row.ParentSlug, "UnknownCategory"));
            }
            else if (!string.IsNullOrWhiteSpace(row.Slug) && IsInLoop(row.Slug))
            {
                errors.Add($"Parent category '{row.ParentSlug}' is under '{row.Slug}' itself, which would make a loop.");
            }

            if (errors.Count > 0)
            {
                categoryRows.Add(new(row, CatalogImportRowStatus.Invalid, null, errors, fieldIssues));
                continue;
            }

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

                if (row.FilterGroups is { Count: > 0 } || row.ExcludedFilterGroups is { Count: > 0 })
                {
                    changes.Add(new("FilterGroups", null, string.Join("; ", (row.FilterGroups ?? []).Concat((row.ExcludedFilterGroups ?? []).Select(g => $"-{g}")))));
                }

                categoryRows.Add(new(row, StatusOf(true, changes), existing.Id, [], [], changes));
            }
            else
            {
                categoryRows.Add(new(row, CatalogImportRowStatus.New, null, [], []));
            }
        }

        // ---------- Collections (dedupe by Name+ParentName since collections have no slug) ----------
        var existingCollections = await db.ProductCollections.AsNoTracking()
            .Select(c => new { c.Id, c.Name, c.Description, c.Color, c.Icon, c.ParentId, c.SortOrder })
            .ToListAsync(cancellationToken);
        var collectionNameById = existingCollections.ToDictionary(c => c.Id, c => c.Name);
        var existingCollectionByKey = existingCollections
            .GroupBy(c => (Name: c.Name, ParentName: c.ParentId.HasValue ? collectionNameById.GetValueOrDefault(c.ParentId.Value) : null), new CollectionKeyComparer())
            .ToDictionary(g => g.Key, g => g.First(), new CollectionKeyComparer());
        var knownCollectionNames = package.Collections
            .Select(c => c.Name)
            .Concat(existingCollections.Select(c => c.Name))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        bool CollectionExists(string name) =>
            knownCollectionNames.Contains(name);

        var collectionRows = new List<CatalogImportPlanRow<ParsedCollectionRow>>();
        foreach (var row in package.Collections)
        {
            var errors = new List<string>();
            var fieldIssues = new List<CatalogImportFieldIssue>();
            if (string.IsNullOrWhiteSpace(row.Name))
            {
                errors.Add("Name is required.");
            }

            TooLong(errors, "Name", row.Name, 200);
            TooLong(errors, "Description", row.Description, 1000);
            TooLong(errors, "Color", row.Color, 20);
            TooLong(errors, "Icon", row.Icon, 50);
            ModeProblem(errors, mode, existingCollectionByKey.ContainsKey((row.Name, row.ParentName)), $"Internal category '{row.Name}'");

            if (!string.IsNullOrWhiteSpace(row.ParentName) && !CollectionExists(row.ParentName))
            {
                errors.Add($"Parent collection '{row.ParentName}' was not found.");
                fieldIssues.Add(new("ParentName", row.ParentName, "UnknownCollection"));
            }

            if (errors.Count > 0)
            {
                collectionRows.Add(new(row, CatalogImportRowStatus.Invalid, null, errors, fieldIssues));
                continue;
            }

            if (existingCollectionByKey.TryGetValue((row.Name, row.ParentName), out var existing))
            {
                var changes = new List<CatalogImportChange>();
                Changed(changes, "Description", existing.Description, row.Description);
                Changed(changes, "Color", existing.Color, row.Color);
                Changed(changes, "Icon", existing.Icon, row.Icon);
                Changed(changes, "SortOrder", existing.SortOrder.ToString(), row.SortOrder?.ToString());
                collectionRows.Add(new(row, StatusOf(true, changes), existing.Id, [], [], changes));
            }
            else
            {
                collectionRows.Add(new(row, CatalogImportRowStatus.New, null, [], []));
            }
        }

        // ---------- Products, option groups, options and variants ----------
        var section = await PlanProductsAsync(
            package,
            package.Products,
            new PlanScope(db, existingProducts, categorySlugById, collectionNameById, CategoryProblem, CollectionExists, skuStrategy, mode, warnings,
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
                errors.Add("Code is required.");
            }

            if (!section.VariantSkus.Contains(row.VariantSku))
            {
                errors.Add($"Variant '{row.VariantSku}' was not found.");
                fieldIssues.Add(new("VariantSku", row.VariantSku, "UnknownVariant"));
            }

            if (row.Currency.Length != 3)
            {
                errors.Add("Currency must be a 3-letter code.");
            }

            if (row.PurchaseCost is < 0)
            {
                errors.Add("PurchaseCost must not be negative.");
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

        // ---------- Prices (the Pricing sheet: one line per variant SKU) ----------
        var existingPricing = await db.ProductVariants.AsNoTracking()
            .Select(v => new { v.Sku, v.PriceOverride, v.CostPrice, v.MemberPrice, v.SalePrice })
            .ToListAsync(cancellationToken);
        var pricingBySku = existingPricing.ToDictionary(v => v.Sku, StringComparer.OrdinalIgnoreCase);
        var skusInFile = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var priceRows = new List<CatalogImportPlanRow<ParsedPriceRow>>();
        foreach (var row in package.Prices ?? [])
        {
            var errors = new List<string>();
            var fieldIssues = new List<CatalogImportFieldIssue>();
            if (row.ParseError is not null)
            {
                errors.Add(row.ParseError);
            }

            if (!pricingBySku.TryGetValue(row.Sku, out var current))
            {
                errors.Add($"Variant '{row.Sku}' was not found.");
                fieldIssues.Add(new("SKU", row.Sku, "UnknownVariant"));
            }

            if (!skusInFile.Add(row.Sku))
            {
                errors.Add($"SKU '{row.Sku}' appears more than once in the file.");
            }

            if (!PriceCurrencies.Contains(row.Currency, StringComparer.OrdinalIgnoreCase))
            {
                errors.Add($"Currency must be one of {string.Join(", ", PriceCurrencies)}.");
            }

            foreach (var (label, amount) in new[] { ("Cost Price", row.CostPrice), ("Normal Price", row.NormalPrice), ("Sale Price", row.SalePrice), ("Elite Price", row.ElitePrice) })
            {
                if (amount is < 0 or > ProductPublishGuard.MaxPrice)
                {
                    errors.Add($"{label} must be between 0 and {ProductPublishGuard.MaxPrice:N0}.");
                }
            }

            if (row.NormalPrice is <= 0)
            {
                errors.Add("Normal Price must be greater than zero.");
            }

            if (row.SalePrice is not null && row.NormalPrice is { } normal && row.SalePrice >= normal)
            {
                errors.Add("Sale Price must be lower than the Normal Price.");
            }

            if (row.SaleStart is { } start && row.SaleEnd is { } end && end < start)
            {
                errors.Add("Sale End must not be before Sale Start.");
            }

            if (row.SalePrice is null && (row.SaleStart is not null || row.SaleEnd is not null))
            {
                warnings.Add($"SKU '{row.Sku}': sale dates were ignored because there is no Sale Price.");
            }

            if (errors.Count > 0 || current is null)
            {
                priceRows.Add(new(row, CatalogImportRowStatus.Invalid, null, errors, fieldIssues));
                continue;
            }

            // Only a USD row can be compared exactly; a row in another currency is converted at run time, so it is always "updated".
            var unchanged = string.Equals(row.Currency, "USD", StringComparison.OrdinalIgnoreCase)
                && (row.CostPrice is null || row.CostPrice == current.CostPrice)
                && (row.NormalPrice is null || row.NormalPrice == current.PriceOverride)
                && (row.ElitePrice is null || row.ElitePrice == current.MemberPrice)
                && row.SalePrice is null;
            priceRows.Add(new(row, unchanged ? CatalogImportRowStatus.Duplicate : CatalogImportRowStatus.Updated, null, [], []));
        }

        // ---------- Supplier mappings: lighter-touch pass-through ----------
        var supplierMappingRows = package.SupplierMappings.Select(row =>
            section.ProductExists(row.ProductImportKey)
                ? new CatalogImportPlanRow<ParsedSupplierMappingRow>(row, CatalogImportRowStatus.New, null, [], [])
                : new CatalogImportPlanRow<ParsedSupplierMappingRow>(
                    row, CatalogImportRowStatus.Invalid, null,
                    [$"Product '{row.ProductImportKey}' was not found."],
                    [new CatalogImportFieldIssue("ProductImportKey", row.ProductImportKey, "UnknownProduct")]))
            .ToList();

        return new CatalogImportPlan(
            categoryRows, collectionRows, section.Products, section.Variants, codeRows, section.Groups, section.Options, supplierMappingRows, warnings, priceRows);
    }

    public static CatalogImportValidationReport ToReport(
        Guid uploadId, Domain.Enums.CatalogPackageFormat format, CatalogImportEntityType entityType, CatalogImportPlan plan)
    {
        var rows = new List<CatalogImportRowResult>();
        rows.AddRange(plan.Categories.Select(r => ToRowResult(r.Row.RowNumber, "Category", r.Row.Slug, r)));
        rows.AddRange(plan.Collections.Select(r => ToRowResult(r.Row.RowNumber, "Collection", r.Row.Name, r)));
        rows.AddRange(plan.Products.Select(r => ToRowResult(r.Row.RowNumber, "Product", string.IsNullOrWhiteSpace(r.Row.NameEn) ? r.Row.ParentSku ?? string.Empty : r.Row.NameEn, r)));
        rows.AddRange(plan.OptionGroups.Select(r => ToRowResult(r.Row.RowNumber, "VariantGroup", r.Row.Key, r)));
        rows.AddRange(plan.Options.Select(r => ToRowResult(r.Row.RowNumber, "VariantOption", r.Row.Value, r)));
        rows.AddRange(plan.Variants.Select(r => ToRowResult(r.Row.RowNumber, "Variant", r.Row.Sku ?? "(auto)", r)));
        rows.AddRange(plan.Codes.Select(r => ToRowResult(r.Row.RowNumber, "Code", MaskCode(r.Row.Code), r)));
        rows.AddRange(plan.SupplierMappings.Select((r, i) => ToRowResult(i + 1, "SupplierMapping", r.Row.ExternalProductId, r)));
        rows.AddRange((plan.Prices ?? []).Select((r, i) => ToRowResult(r.Row.RowNumber, "Price", r.Row.Sku, r)));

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
            rows.Count(r => r.Status == CatalogImportRowStatus.Skip));
        return report with { Fingerprint = CatalogImportPlanner.Fingerprint(report) };
    }

    private static CatalogImportRowResult ToRowResult<TRow>(int rowNumber, string entityType, string label, CatalogImportPlanRow<TRow> planRow) =>
        new(rowNumber, entityType, label, planRow.Status, planRow.Errors, planRow.FieldIssues, planRow.Changes);

    private static string MaskCode(string code) =>
        code.Length <= 4 ? "****" : $"{code[..2]}****{code[^2..]}";

    public static string? CategoryStatus(ParsedCategoryRow row) =>
        NullIfBlank(row.Status) ?? row.IsActive switch { true => "Active", false => "Inactive", null => null };

    private sealed class CollectionKeyComparer : IEqualityComparer<(string Name, string? ParentName)>
    {
        public bool Equals((string Name, string? ParentName) x, (string Name, string? ParentName) y) =>
            string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.ParentName ?? string.Empty, y.ParentName ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Name, string? ParentName) obj) =>
            HashCode.Combine(obj.Name.ToUpperInvariant(), (obj.ParentName ?? string.Empty).ToUpperInvariant());
    }
}
