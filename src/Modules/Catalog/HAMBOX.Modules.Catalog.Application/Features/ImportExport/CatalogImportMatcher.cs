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
/// Duplicate-detection keys: Category by <c>Slug</c>, Product by case-insensitive
/// (<c>CategorySlug</c>, <c>NameEn</c>), Variant by <c>Sku</c>, Code by <c>CodeHash</c> — see
/// <see cref="CatalogDedupeKeys"/>. "Updated" vs. "Duplicate" is decided by comparing the row's
/// other fields against the existing record: identical → Duplicate (a true no-op), any difference
/// → Updated (this row would change something once a strategy other than Skip is applied).
/// </summary>
public static class CatalogImportMatcher
{
    private static readonly HashSet<string> CategoryStatuses = new(["Draft", "Active", "Inactive"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The currencies a price sheet may be written in (the platform's supported display currencies).</summary>
    public static readonly string[] PriceCurrencies = ["USD", "EUR", "EGP", "SAR"];

    /// <summary>Matches the Product.NameEn/NameAr column length.</summary>
    private const int ProductNameMaxLength = 200;

    /// <summary>Sanity ceiling for the legacy initial StockQuantity column.</summary>
    private const int ProductStockMaxQuantity = 1_000_000;

    public static async Task<CatalogImportPlan> BuildPlanAsync(
        ParsedCatalogPackage package, ICatalogDbContext db, CatalogSkuStrategy skuStrategy, CancellationToken cancellationToken)
    {
        var warnings = new List<string>();

        // ---------- Categories ----------
        var existingCategories = await db.Categories.AsNoTracking()
            .Select(c => new { c.Id, c.Slug, c.NameEn, c.NameAr, c.IsActive, c.SortOrder, c.IsDraft, c.DescriptionHtml, c.DescriptionAr })
            .ToListAsync(cancellationToken);
        var existingCategoryBySlug = existingCategories
            .ToDictionary(c => c.Slug, StringComparer.OrdinalIgnoreCase);
        var packageCategorySlugs = package.Categories
            .Select(c => c.Slug)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        bool CategoryExists(string slug) => existingCategoryBySlug.ContainsKey(slug) || packageCategorySlugs.Contains(slug);

        // Auto-create any category a product references (primary or additional) that isn't already
        // known by slug, package row, or friendly name — a bulk import should never fail a product
        // just because nobody created its category first. A blank CategorySlug cell was already
        // rewritten to the well-known "uncategorized" fallback by CatalogImportLookupResolver, so it
        // flows through this same path and gets created (as "Uncategorized") the first time it's used.
        var categoryValueToSlug = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var autoCreatedCategoryRows = new List<ParsedCategoryRow>();
        foreach (var value in package.Products
            .SelectMany(p => new[] { p.CategorySlug }.Concat(p.AdditionalCategorySlugs))
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (CategoryExists(value))
            {
                continue;
            }

            var slug = Slugify(value);
            categoryValueToSlug[value] = slug;
            if (CategoryExists(slug))
            {
                continue;
            }

            var isDefaultCategory = string.Equals(value, CatalogImportLookupResolver.DefaultCategorySlug, StringComparison.OrdinalIgnoreCase);
            var nameEn = isDefaultCategory ? "Uncategorized" : value;
            var nameAr = isDefaultCategory ? "غير مصنف" : null;
            autoCreatedCategoryRows.Add(new ParsedCategoryRow(0, slug, nameEn, nameAr, null, true, 0));
            packageCategorySlugs.Add(slug);
        }

        // Products carry the raw typed category value until here — rewrite it to the resolved/created
        // slug so every later lookup (dedupe key, CategoryExists, Execute's slugToId) agrees.
        var normalizedProducts = package.Products
            .Select(p => p with
            {
                CategorySlug = categoryValueToSlug.GetValueOrDefault(p.CategorySlug, p.CategorySlug),
                AdditionalCategorySlugs = p.AdditionalCategorySlugs.Select(s => categoryValueToSlug.GetValueOrDefault(s, s)).ToList(),
            })
            .ToList();

        var categoryRows = new List<CatalogImportPlanRow<ParsedCategoryRow>>();
        foreach (var row in package.Categories.Concat(autoCreatedCategoryRows))
        {
            var errors = new List<string>();
            var fieldIssues = new List<CatalogImportFieldIssue>();
            if (string.IsNullOrWhiteSpace(row.Slug))
            {
                errors.Add("Slug is required.");
            }

            if (string.IsNullOrWhiteSpace(row.NameEn))
            {
                errors.Add("NameEn is required.");
            }

            if (!string.IsNullOrWhiteSpace(row.Status) && !CategoryStatuses.Contains(row.Status))
            {
                errors.Add("Status must be Draft, Active or Inactive.");
            }

            if (!string.IsNullOrWhiteSpace(row.ParentSlug) && !CategoryExists(row.ParentSlug))
            {
                errors.Add($"Parent category '{row.ParentSlug}' was not found.");
                fieldIssues.Add(new("ParentSlug", row.ParentSlug, "UnknownCategory"));
            }

            if (errors.Count > 0)
            {
                categoryRows.Add(new(row, CatalogImportRowStatus.Invalid, null, errors, fieldIssues));
                continue;
            }

            if (existingCategoryBySlug.TryGetValue(row.Slug, out var existing))
            {
                var changed = !string.Equals(existing.NameEn, row.NameEn, StringComparison.Ordinal)
                    || !string.Equals(existing.NameAr, row.NameAr ?? row.NameEn, StringComparison.Ordinal)
                    || existing.IsActive != row.IsActive
                    || existing.SortOrder != row.SortOrder
                    || existing.IsDraft != string.Equals(row.Status, "Draft", StringComparison.OrdinalIgnoreCase)
                    || (row.DescriptionEn is not null && !string.Equals(existing.DescriptionHtml, row.DescriptionEn, StringComparison.Ordinal))
                    || (row.DescriptionAr is not null && !string.Equals(existing.DescriptionAr, row.DescriptionAr, StringComparison.Ordinal))
                    || row.FilterGroups is { Count: > 0 }
                    || row.ExcludedFilterGroups is { Count: > 0 };
                categoryRows.Add(new(row, changed ? CatalogImportRowStatus.Updated : CatalogImportRowStatus.Duplicate, existing.Id, [], []));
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
        var packageCollectionNames = package.Collections
            .Select(c => c.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        bool CollectionExists(string name) =>
            existingCollectionByKey.Keys.Any(k => string.Equals(k.Name, name, StringComparison.OrdinalIgnoreCase))
            || packageCollectionNames.Contains(name);

        // Auto-create any collection a product references that isn't already known — same rationale
        // as the category auto-create above.
        var autoCreatedCollectionRows = package.Products
            .SelectMany(p => p.CollectionNames ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(n => !CollectionExists(n))
            .Select(n => new ParsedCollectionRow(0, n, null, null, null, null, 0))
            .ToList();
        foreach (var row in autoCreatedCollectionRows)
        {
            packageCollectionNames.Add(row.Name);
        }

        var collectionRows = new List<CatalogImportPlanRow<ParsedCollectionRow>>();
        foreach (var row in package.Collections.Concat(autoCreatedCollectionRows))
        {
            var errors = new List<string>();
            var fieldIssues = new List<CatalogImportFieldIssue>();
            if (string.IsNullOrWhiteSpace(row.Name))
            {
                errors.Add("Name is required.");
            }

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
                var changed = !string.Equals(existing.Description ?? string.Empty, row.Description ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(existing.Color ?? string.Empty, row.Color ?? string.Empty, StringComparison.Ordinal)
                    || !string.Equals(existing.Icon ?? string.Empty, row.Icon ?? string.Empty, StringComparison.Ordinal)
                    || existing.SortOrder != row.SortOrder;
                collectionRows.Add(new(row, changed ? CatalogImportRowStatus.Updated : CatalogImportRowStatus.Duplicate, existing.Id, [], []));
            }
            else
            {
                collectionRows.Add(new(row, CatalogImportRowStatus.New, null, [], []));
            }
        }

        // ---------- Products ----------
        var existingProducts = await db.Products.AsNoTracking()
            .Select(p => new
            {
                p.Id, p.NameEn, p.NameAr, p.DescriptionEn, p.DescriptionAr, p.Price, p.Status,
                p.StockQuantity, p.CategoryId, p.ParentSku, p.SortOrder,
            })
            .ToListAsync(cancellationToken);
        var categorySlugById = existingCategories.ToDictionary(c => c.Id, c => c.Slug);

        // Nothing in the schema stops two products sharing a (category, name) pair — dedupe by
        // taking the first match rather than assuming uniqueness a naive ToDictionary would crash on.
        var existingProductByKey = existingProducts
            .Where(p => categorySlugById.ContainsKey(p.CategoryId))
            .GroupBy(p => (Slug: categorySlugById[p.CategoryId], p.NameEn), new ProductKeyComparer())
            .ToDictionary(g => g.Key, g => g.First(), new ProductKeyComparer());

        var existingProductByParentSku = existingProducts
            .Where(p => !string.IsNullOrWhiteSpace(p.ParentSku))
            .GroupBy(p => p.ParentSku!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var existingProductById = existingProducts.ToDictionary(p => p.Id);

        var productRows = new List<CatalogImportPlanRow<ParsedProductRow>>();
        var productIdByImportKey = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var parentSkusInFile = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in normalizedProducts)
        {
            var errors = new List<string>();
            var fieldIssues = new List<CatalogImportFieldIssue>();
            if (string.IsNullOrWhiteSpace(row.NameEn))
            {
                errors.Add("NameEn is required.");
            }

            if ((row.NameEn ?? string.Empty).Length > ProductNameMaxLength || (row.NameAr ?? string.Empty).Length > ProductNameMaxLength)
            {
                errors.Add($"Product names must be {ProductNameMaxLength} characters or fewer.");
            }

            if (row.Price is < 0)
            {
                errors.Add("Price must not be negative.");
            }
            else if (row.Price > ProductPublishGuard.MaxPrice)
            {
                errors.Add($"Price must not exceed {ProductPublishGuard.MaxPrice:N0}.");
            }

            if (row.StockQuantity < 0)
            {
                errors.Add("StockQuantity must not be negative.");
            }
            else if (row.StockQuantity > ProductStockMaxQuantity)
            {
                errors.Add($"StockQuantity must not exceed {ProductStockMaxQuantity:N0}.");
            }

            if (!string.IsNullOrWhiteSpace(row.Status)
                && (!Enum.TryParse<ProductStatus>(row.Status, ignoreCase: true, out var parsedStatus) || !Enum.IsDefined(parsedStatus)))
            {
                errors.Add("Status must be Draft, Active, Inactive or Archived.");
            }

            if (!CategoryExists(row.CategorySlug))
            {
                errors.Add($"Category '{row.CategorySlug}' was not found.");
                fieldIssues.Add(new("CategorySlug", row.CategorySlug, "UnknownCategory"));
            }

            foreach (var additionalSlug in row.AdditionalCategorySlugs)
            {
                if (!CategoryExists(additionalSlug))
                {
                    errors.Add($"Additional category '{additionalSlug}' was not found.");
                    fieldIssues.Add(new("AdditionalCategorySlugs", additionalSlug, "UnknownCategory"));
                }
            }

            foreach (var collectionName in row.CollectionNames ?? [])
            {
                if (!CollectionExists(collectionName))
                {
                    errors.Add($"Collection '{collectionName}' was not found.");
                    fieldIssues.Add(new("CollectionNames", collectionName, "UnknownCollection"));
                }
            }

            var hasParentSku = !string.IsNullOrWhiteSpace(row.ParentSku);
            if (hasParentSku)
            {
                if (!parentSkusInFile.Add(row.ParentSku!))
                {
                    errors.Add($"Parent SKU '{row.ParentSku}' appears more than once in the file.");
                    fieldIssues.Add(new("SKU", row.ParentSku!, "DuplicateSku"));
                }

                var skuExists = existingProductByParentSku.ContainsKey(row.ParentSku!)
                    || Guid.TryParse(row.ParentSku, out var parentId) && existingProductById.ContainsKey(parentId);
                if (row.Operation == CatalogImportOperation.Create && skuExists)
                {
                    errors.Add($"Parent SKU '{row.ParentSku}' already exists; Create was requested, so the row was skipped.");
                }

                if (row.Operation is CatalogImportOperation.Update or CatalogImportOperation.Move or CatalogImportOperation.Replace && !skuExists)
                {
                    errors.Add($"Parent SKU '{row.ParentSku}' was not found; {row.Operation} requires an existing parent.");
                    fieldIssues.Add(new("SKU", row.ParentSku!, "UnknownParentSku"));
                }
            }

            if (errors.Count > 0)
            {
                productRows.Add(new(row, CatalogImportRowStatus.Invalid, null, errors, fieldIssues));
                continue;
            }

            var existing = hasParentSku
                ? existingProductByParentSku.GetValueOrDefault(row.ParentSku!)
                  ?? (Guid.TryParse(row.ParentSku, out var parsedParentId) ? existingProductById.GetValueOrDefault(parsedParentId) : null)
                : existingProductByKey.GetValueOrDefault((row.CategorySlug, row.NameEn));

            if (existing is not null)
            {
                if (!string.IsNullOrWhiteSpace(row.ImportKey))
                {
                    productIdByImportKey[row.ImportKey] = existing.Id;
                }

                if (hasParentSku)
                {
                    productIdByImportKey[row.ParentSku!] = existing.Id;
                }

                var changes = new List<CatalogImportChange>();
                if (!string.Equals(existing.NameEn, row.NameEn, StringComparison.Ordinal))
                {
                    changes.Add(new("NameEn", existing.NameEn, row.NameEn));
                }

                if (row.DescriptionEn is not null && !string.Equals(existing.DescriptionEn, row.DescriptionEn, StringComparison.Ordinal))
                {
                    changes.Add(new("DescriptionEn", existing.DescriptionEn, row.DescriptionEn));
                }

                if (categorySlugById.TryGetValue(existing.CategoryId, out var oldSlug) && !string.Equals(oldSlug, row.CategorySlug, StringComparison.OrdinalIgnoreCase))
                {
                    changes.Add(new("Category", oldSlug, row.CategorySlug));
                }

                if (row.Status is not null && !string.Equals(existing.Status.ToString(), row.Status, StringComparison.OrdinalIgnoreCase))
                {
                    changes.Add(new("Status", existing.Status.ToString(), row.Status));
                }

                if (row.SortOrder is { } order && existing.SortOrder != order)
                {
                    changes.Add(new("SortOrder", existing.SortOrder.ToString(), order.ToString()));
                }

                var changed = (row.Price is not null && existing.Price != row.Price)
                    || existing.StockQuantity != row.StockQuantity
                    || changes.Count > 0
                    || (row.NameAr is not null && !string.Equals(existing.NameAr, row.NameAr, StringComparison.Ordinal));
                var status = row.Operation == CatalogImportOperation.Skip
                    ? CatalogImportRowStatus.Skip
                    : changed ? CatalogImportRowStatus.Updated : CatalogImportRowStatus.Duplicate;
                productRows.Add(new(row, status, existing.Id, [], [], changes));
            }
            else
            {
                productRows.Add(new(row, CatalogImportRowStatus.New, null, [], []));
            }
        }

        bool ProductResolvable(string importKey) =>
            normalizedProducts.Any(p => string.Equals(p.ImportKey, importKey, StringComparison.OrdinalIgnoreCase))
            || existingProductByParentSku.ContainsKey(importKey)
            || productIdByImportKey.ContainsKey(importKey)
            || Guid.TryParse(importKey, out var productId) && existingProductById.ContainsKey(productId);

        // ---------- Variant option groups / options (resolved before Variants, since a variant's
        // SelectedOptionValues must be checked against them) ----------
        var existingOptionGroups = await db.ProductOptionGroups.AsNoTracking()
            .Select(g => new { g.Id, g.ProductId, g.Key })
            .ToListAsync(cancellationToken);
        var existingOptionGroupKeysByProduct = existingOptionGroups
            .GroupBy(g => g.ProductId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Key).ToHashSet(StringComparer.OrdinalIgnoreCase));

        bool OptionGroupResolvable(string productImportKey, string groupKey)
        {
            if (package.OptionGroups.Any(g =>
                    string.Equals(g.ProductImportKey, productImportKey, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(g.Key, groupKey, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            Guid? existingProductId = productIdByImportKey.TryGetValue(productImportKey, out var mappedProductId)
                ? mappedProductId
                : existingProductByParentSku.GetValueOrDefault(productImportKey)?.Id;

            return existingProductId is { } id
                && existingOptionGroupKeysByProduct.TryGetValue(id, out var keys)
                && keys.Contains(groupKey);
        }

        var packageOptionGroupKeys = new HashSet<(string ProductImportKey, string Key)>(new ProductScopedKeyComparer());
        var optionGroupRows = new List<CatalogImportPlanRow<ParsedOptionGroupRow>>();
        foreach (var row in package.OptionGroups)
        {
            var errors = new List<string>();
            var fieldIssues = new List<CatalogImportFieldIssue>();

            if (!ProductResolvable(row.ProductImportKey))
            {
                errors.Add($"Product '{row.ProductImportKey}' was not found.");
                fieldIssues.Add(new("ProductImportKey", row.ProductImportKey, "UnknownProduct"));
            }

            if (!string.IsNullOrWhiteSpace(row.ParentKey) && !OptionGroupResolvable(row.ProductImportKey, row.ParentKey))
            {
                errors.Add($"Parent variant group '{row.ParentKey}' was not found.");
                fieldIssues.Add(new("ParentKey", row.ParentKey, "UnknownVariantGroup"));
            }

            if (!packageOptionGroupKeys.Add((row.ProductImportKey, row.Key)))
            {
                errors.Add($"Variant group '{row.Key}' appears more than once for product '{row.ProductImportKey}'.");
                fieldIssues.Add(new("GroupKey", row.Key, "DuplicateVariantGroup"));
            }

            optionGroupRows.Add(errors.Count > 0
                ? new(row, CatalogImportRowStatus.Invalid, null, errors, fieldIssues)
                : new(row, CatalogImportRowStatus.New, null, [], []));
        }

        var packageOptionValues = new HashSet<(string ProductImportKey, string Value)>(new ProductScopedKeyComparer());
        var packageOptionPairs = new HashSet<(string ProductImportKey, string GroupKey, string Value)>();
        var optionRows = new List<CatalogImportPlanRow<ParsedOptionRow>>();
        foreach (var row in package.Options)
        {
            var errors = new List<string>();
            var fieldIssues = new List<CatalogImportFieldIssue>();

            if (!ProductResolvable(row.ProductImportKey))
            {
                errors.Add($"Product '{row.ProductImportKey}' was not found.");
                fieldIssues.Add(new("ProductImportKey", row.ProductImportKey, "UnknownProduct"));
            }
            else if (!OptionGroupResolvable(row.ProductImportKey, row.GroupKey))
            {
                errors.Add($"Variant group '{row.GroupKey}' was not found.");
                fieldIssues.Add(new("GroupKey", row.GroupKey, "UnknownVariantGroup"));
            }

            if (!packageOptionValues.Add((row.ProductImportKey, row.Value)))
            {
                errors.Add($"Variant option '{row.Value}' appears more than once for product '{row.ProductImportKey}'.");
                fieldIssues.Add(new("Value", row.Value, "DuplicateVariantOption"));
            }

            packageOptionPairs.Add((row.ProductImportKey.ToUpperInvariant(), row.GroupKey.ToUpperInvariant(), row.Value.ToUpperInvariant()));

            optionRows.Add(errors.Count > 0
                ? new(row, CatalogImportRowStatus.Invalid, null, errors, fieldIssues)
                : new(row, CatalogImportRowStatus.New, null, [], []));
        }

        bool OptionValueResolvable(string productImportKey, string value) =>
            packageOptionValues.Contains((productImportKey, value));

        bool OptionPairResolvable(string productImportKey, string groupKey, string value) =>
            packageOptionPairs.Contains((productImportKey.ToUpperInvariant(), groupKey.ToUpperInvariant(), value.ToUpperInvariant()));

        // ---------- Variants ----------
        var existingVariants = await db.ProductVariants.AsNoTracking()
            .Select(v => new { v.Id, v.Sku, v.PriceOverride, v.ComparePrice, v.Status, v.LowStockThreshold, v.ProductId, v.SortOrder, v.DescriptionHtml })
            .ToListAsync(cancellationToken);
        var existingVariantBySku = existingVariants
            .GroupBy(v => v.Sku, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        Guid? ResolveProductId(string importKey)
        {
            if (productIdByImportKey.TryGetValue(importKey, out var mappedProductId))
            {
                return mappedProductId;
            }

            return existingProductByParentSku.GetValueOrDefault(importKey)?.Id
                ?? (Guid.TryParse(importKey, out var parsed) ? parsed : null);
        }

        var variantSkusInFile = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var variantCombinationsInFile = new HashSet<(string ProductKey, string Combination)>();
        var variantRows = new List<CatalogImportPlanRow<ParsedVariantRow>>();
        foreach (var row in package.Variants)
        {
            var errors = new List<string>();
            var fieldIssues = new List<CatalogImportFieldIssue>();
            var hasSku = !string.IsNullOrWhiteSpace(row.Sku);

            if (!hasSku && skuStrategy == CatalogSkuStrategy.UseImportedSku)
            {
                errors.Add("Sku is required.");
            }

            if (hasSku && !variantSkusInFile.Add(row.Sku!))
            {
                errors.Add($"Variant SKU '{row.Sku}' appears more than once in the file.");
                fieldIssues.Add(new("Sku", row.Sku!, "DuplicateSku"));
            }

            if (!ProductResolvable(row.ProductImportKey))
            {
                errors.Add($"Product '{row.ProductImportKey}' was not found.");
                fieldIssues.Add(new("ProductImportKey", row.ProductImportKey, "UnknownProduct"));
            }

            var pairs = row.SelectedOptionPairs ?? [];
            var selectedValues = pairs.Count > 0 ? pairs.Select(p => p.Value).ToList() : row.SelectedOptionValues;
            foreach (var pair in pairs)
            {
                if (!OptionPairResolvable(row.ProductImportKey, pair.Key, pair.Value))
                {
                    errors.Add($"Variant option '{pair.Key}={pair.Value}' was not found.");
                    fieldIssues.Add(new("SelectedOptionPairs", $"{pair.Key}={pair.Value}", "UnknownVariantOption"));
                }
            }

            IReadOnlyList<string> noValues = [];
            foreach (var optionValue in pairs.Count > 0 ? noValues : row.SelectedOptionValues)
            {
                if (!OptionValueResolvable(row.ProductImportKey, optionValue))
                {
                    errors.Add($"Variant option '{optionValue}' was not found.");
                    fieldIssues.Add(new("SelectedOptionValues", optionValue, "UnknownVariantOption"));
                }
            }

            var combination = string.Join("|", (pairs.Count > 0
                    ? pairs.Select(p => $"{p.Key.ToUpperInvariant()}={p.Value.ToUpperInvariant()}")
                    : selectedValues.Select(v => v.ToUpperInvariant()))
                .OrderBy(v => v, StringComparer.Ordinal));
            if (!variantCombinationsInFile.Add((row.ProductImportKey.ToUpperInvariant(), combination)))
            {
                errors.Add($"Duplicate variant combination for product '{row.ProductImportKey}'.");
            }

            if (row.PriceOverride is < 0)
            {
                errors.Add("PriceOverride must not be negative.");
            }

            if (row.ComparePrice is < 0)
            {
                errors.Add("ComparePrice must not be negative.");
            }

            if (row.LowStockThreshold < 0)
            {
                errors.Add("LowStockThreshold must not be negative.");
            }

            var existing = hasSku && skuStrategy != CatalogSkuStrategy.AutoGenerate && existingVariantBySku.TryGetValue(row.Sku!, out var found) ? found : null;
            if (row.Operation == CatalogImportOperation.Create && existing is not null)
            {
                errors.Add($"Variant SKU '{row.Sku}' already exists; Create was requested, so the row was skipped.");
            }

            if (row.Operation is CatalogImportOperation.Update or CatalogImportOperation.Move or CatalogImportOperation.Replace or CatalogImportOperation.Skip && existing is null)
            {
                errors.Add($"Variant SKU '{row.Sku}' was not found; {row.Operation} requires an existing variant.");
            }

            if (errors.Count > 0)
            {
                variantRows.Add(new(row, CatalogImportRowStatus.Invalid, existing?.Id, errors, fieldIssues));
                continue;
            }

            if (row.MembershipPlanId is not null)
            {
                warnings.Add($"Variant '{row.Sku}': membership plan link was not migrated — reassign it manually.");
            }

            if (selectedValues.Count == 0 && row.Operation != CatalogImportOperation.Skip)
            {
                warnings.Add($"Variant '{row.Sku}': no selected options; the row was imported without variant options.");
            }

            if (row.Operation == CatalogImportOperation.Skip)
            {
                variantRows.Add(new(row, CatalogImportRowStatus.Skip, existing!.Id, [], [], []));
                continue;
            }

            if (existing is null)
            {
                variantRows.Add(new(row, CatalogImportRowStatus.New, null, [], []));
                continue;
            }

            var targetProductId = ResolveProductId(row.ProductImportKey);
            var targetParent = normalizedProducts.FirstOrDefault(p => string.Equals(p.ImportKey, row.ProductImportKey, StringComparison.OrdinalIgnoreCase))?.ParentSku ?? row.ProductImportKey;
            var currentParent = existingProductById.GetValueOrDefault(existing.ProductId);
            var changes = new List<CatalogImportChange>();
            if (targetProductId is { } productId && productId != existing.ProductId || row.Operation == CatalogImportOperation.Move)
            {
                changes.Add(new("ParentSku", currentParent?.ParentSku ?? currentParent?.NameEn, targetParent));
            }

            if (row.PriceOverride is { } price && existing.PriceOverride != price)
            {
                changes.Add(new("PriceOverride", existing.PriceOverride?.ToString(), price.ToString()));
            }

            if (row.ComparePrice is { } compare && existing.ComparePrice != compare)
            {
                changes.Add(new("ComparePrice", existing.ComparePrice?.ToString(), compare.ToString()));
            }

            if (row.Status is { } statusText && !string.Equals(existing.Status.ToString(), statusText, StringComparison.OrdinalIgnoreCase))
            {
                changes.Add(new("Status", existing.Status.ToString(), statusText));
            }

            if (row.SortOrder is { } order && existing.SortOrder != order)
            {
                changes.Add(new("SortOrder", existing.SortOrder.ToString(), order.ToString()));
            }

            if (row.LowStockThreshold != existing.LowStockThreshold)
            {
                changes.Add(new("LowStockThreshold", existing.LowStockThreshold.ToString(), row.LowStockThreshold.ToString()));
            }

            if (row.Description is { } description && !string.Equals(existing.DescriptionHtml, description, StringComparison.Ordinal))
            {
                changes.Add(new("Description", existing.DescriptionHtml, description));
            }

            if (row.ReplaceOptions || row.Operation == CatalogImportOperation.Replace)
            {
                changes.Add(new("Options", "existing", string.Join(", ", selectedValues)));
            }

            var moving = targetProductId is { } moveId && moveId != existing.ProductId || row.Operation == CatalogImportOperation.Move;
            var replacing = row.ReplaceOptions || row.Operation == CatalogImportOperation.Replace;
            var status = moving ? CatalogImportRowStatus.Move
                : replacing ? CatalogImportRowStatus.Replace
                : changes.Count > 0 ? CatalogImportRowStatus.Updated
                : CatalogImportRowStatus.Duplicate;
            variantRows.Add(new(row, status, existing.Id, [], [new CatalogImportFieldIssue("Sku", row.Sku!, "DuplicateSku")], changes));
        }

        var packageVariantSkus = package.Variants
            .Where(v => !string.IsNullOrWhiteSpace(v.Sku))
            .Select(v => v.Sku!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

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

            if (!packageVariantSkus.Contains(row.VariantSku) && !existingVariantBySku.ContainsKey(row.VariantSku))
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
            ProductResolvable(row.ProductImportKey)
                ? new CatalogImportPlanRow<ParsedSupplierMappingRow>(row, CatalogImportRowStatus.New, null, [], [])
                : new CatalogImportPlanRow<ParsedSupplierMappingRow>(
                    row, CatalogImportRowStatus.Invalid, null,
                    [$"Product '{row.ProductImportKey}' was not found."],
                    [new CatalogImportFieldIssue("ProductImportKey", row.ProductImportKey, "UnknownProduct")]))
            .ToList();

        return new CatalogImportPlan(
            categoryRows, collectionRows, productRows, variantRows, codeRows, optionGroupRows, optionRows, supplierMappingRows, warnings, priceRows);
    }

    public static CatalogImportValidationReport ToReport(
        Guid uploadId, Domain.Enums.CatalogPackageFormat format, CatalogImportEntityType entityType, CatalogImportPlan plan)
    {
        var rows = new List<CatalogImportRowResult>();
        rows.AddRange(plan.Categories.Select((r, i) => ToRowResult(i + 1, "Category", r.Row.Slug, r)));
        rows.AddRange(plan.Collections.Select((r, i) => ToRowResult(i + 1, "Collection", r.Row.Name, r)));
        rows.AddRange(plan.Products.Select((r, i) => ToRowResult(i + 1, "Product", r.Row.NameEn, r)));
        rows.AddRange(plan.OptionGroups.Select((r, i) => ToRowResult(i + 1, "VariantGroup", r.Row.Key, r)));
        rows.AddRange(plan.Options.Select((r, i) => ToRowResult(i + 1, "VariantOption", r.Row.Value, r)));
        rows.AddRange(plan.Variants.Select((r, i) => ToRowResult(i + 1, "Variant", r.Row.Sku ?? "(auto)", r)));
        rows.AddRange(plan.Codes.Select((r, i) => ToRowResult(i + 1, "Code", MaskCode(r.Row.Code), r)));
        rows.AddRange(plan.SupplierMappings.Select((r, i) => ToRowResult(i + 1, "SupplierMapping", r.Row.ExternalProductId, r)));
        rows.AddRange((plan.Prices ?? []).Select((r, i) => ToRowResult(r.Row.RowNumber, "Price", r.Row.Sku, r)));

        return new CatalogImportValidationReport(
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
    }

    private static CatalogImportRowResult ToRowResult<TRow>(int rowNumber, string entityType, string label, CatalogImportPlanRow<TRow> planRow) =>
        new(rowNumber, entityType, label, planRow.Status, planRow.Errors, planRow.FieldIssues, planRow.Changes);

    private static string MaskCode(string code) =>
        code.Length <= 4 ? "****" : $"{code[..2]}****{code[^2..]}";

    private static string Slugify(string value) => CatalogSlug.From(value);

    private sealed class ProductKeyComparer : IEqualityComparer<(string Slug, string? NameEn)>
    {
        public bool Equals((string Slug, string? NameEn) x, (string Slug, string? NameEn) y) =>
            string.Equals(x.Slug, y.Slug, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.NameEn ?? string.Empty, y.NameEn ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Slug, string? NameEn) obj) =>
            HashCode.Combine(obj.Slug.ToUpperInvariant(), (obj.NameEn ?? string.Empty).ToUpperInvariant());
    }

    private sealed class CollectionKeyComparer : IEqualityComparer<(string Name, string? ParentName)>
    {
        public bool Equals((string Name, string? ParentName) x, (string Name, string? ParentName) y) =>
            string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.ParentName ?? string.Empty, y.ParentName ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Name, string? ParentName) obj) =>
            HashCode.Combine(obj.Name.ToUpperInvariant(), (obj.ParentName ?? string.Empty).ToUpperInvariant());
    }

    /// <summary>Matches a (ProductImportKey, Value) pair case-insensitively — used for both option-group-key and option-value scoping.</summary>
    private sealed class ProductScopedKeyComparer : IEqualityComparer<(string ProductImportKey, string Value)>
    {
        public bool Equals((string ProductImportKey, string Value) x, (string ProductImportKey, string Value) y) =>
            string.Equals(x.ProductImportKey, y.ProductImportKey, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Value, y.Value, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string ProductImportKey, string Value) obj) =>
            HashCode.Combine(obj.ProductImportKey.ToUpperInvariant(), obj.Value.ToUpperInvariant());
    }
}
