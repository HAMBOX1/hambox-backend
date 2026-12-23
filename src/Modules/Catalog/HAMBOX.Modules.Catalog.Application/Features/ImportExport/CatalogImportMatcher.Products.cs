using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Services;
using HAMBOX.Modules.Catalog.Application.Features.Products;
using HAMBOX.Modules.Catalog.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Catalog.Application.Features.ImportExport;

public static partial class CatalogImportMatcher
{
    private const int SkuMaxLength = 100;
    private const int AdditionalDescriptionMaxLength = 4000;
    private const int OptionKeyMaxLength = 100;
    private const int OptionLabelMaxLength = 200;

    private static readonly string[] ProductClearFields =
        ["Description", "AdditionalDescription", "AdditionalCategories", "InternalCategories", ParsedLimits.Field];

    private static readonly string[] VariantClearFields =
        ["Name", "Description", "AdditionalDescription", "PrimaryCategory", "AdditionalCategories", "InternalCategories", "MainImageRef", "VariantOptions", ParsedLimits.Field];

    private sealed record ExistingProduct(
        Guid Id, string NameEn, string NameAr, string DescriptionEn, string DescriptionAr,
        string? AdditionalDescriptionEn, string? AdditionalDescriptionAr, decimal Price, ProductStatus Status,
        Guid CategoryId, string? ParentSku, int SortOrder, List<Guid> AdditionalCategoryIds, List<Guid> CollectionIds,
        EffectiveLimits Limits);

    private sealed record ExistingGroup(
        Guid Id, Guid ProductId, Guid? ParentOptionId, string Key, string DisplayName, string? DisplayNameAr, int SortOrder, bool IsRequired);

    private sealed record ExistingOption(Guid Id, Guid GroupId, string Value, string Label, string? LabelAr, int SortOrder);

    private sealed record ExistingVariant(
        Guid Id, string Sku, decimal? PriceOverride, decimal? ComparePrice, ProductVariantStatus Status, int LowStockThreshold,
        Guid ProductId, int SortOrder, string? DescriptionHtml, List<Guid> OptionIds)
    {
        public ExistingContent Content { get; init; } = ExistingContent.Empty;
    }

    /// <summary>The products already in the database, and how a sheet's row or reference finds one.</summary>
    private sealed class ProductIndex
    {
        public required IReadOnlyDictionary<Guid, ExistingProduct> ById { get; init; }
        public required CatalogProductLookup Live { get; init; }
        public required CatalogProductLookup Deleted { get; init; }
        public required ILookup<(string Slug, string Name), ExistingProduct> ByCategoryAndName { get; init; }
        public required ILookup<string, ExistingProduct> ByName { get; init; }

        /// <summary>By SKU when the row has one; otherwise by category and name. A name alone never identifies a product.</summary>
        public ExistingProduct? Match(ParsedProductRow row)
        {
            if (!string.IsNullOrWhiteSpace(row.ParentSku))
            {
                return Live.Find(row.ParentSku) is { } id ? ById[id] : null;
            }

            return string.IsNullOrWhiteSpace(row.CategorySlug)
                ? null
                : ByCategoryAndName[(Fold(row.CategorySlug), Fold(row.NameEn))].FirstOrDefault();
        }
    }

    private static string Fold(string? value) => (value ?? string.Empty).Trim().ToUpperInvariant();

    private static async Task<ProductIndex> LoadProductsAsync(
        ICatalogDbContext db, IReadOnlyDictionary<Guid, string> categorySlugById, CancellationToken cancellationToken)
    {
        var products = await db.Products.AsNoTracking()
            .Select(p => new ExistingProduct(
                p.Id, p.NameEn, p.NameAr, p.DescriptionEn, p.DescriptionAr, p.AdditionalDescriptionEn, p.AdditionalDescriptionAr,
                p.Price, p.Status, p.CategoryId, p.ParentSku, p.SortOrder,
                p.AdditionalCategories.Select(c => c.CategoryId).ToList(),
                p.Collections.Select(c => c.CollectionId).ToList(),
                new EffectiveLimits(p.MaxQuantityPerOrder, p.MaxQuantityPerUserPerDay, p.RequiresManualReview, p.ExemptMembersFromPurchaseLimits)))
            .ToListAsync(cancellationToken);
        var deleted = await db.Products.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.IsDeleted)
            .Select(p => new { p.Id, p.ParentSku })
            .ToListAsync(cancellationToken);
        return new ProductIndex
        {
            ById = products.ToDictionary(p => p.Id),
            Live = new CatalogProductLookup(products.Select(p => (p.Id, p.ParentSku))),
            Deleted = new CatalogProductLookup(deleted.Select(p => (p.Id, p.ParentSku))),
            ByCategoryAndName = products
                .Where(p => categorySlugById.ContainsKey(p.CategoryId))
                .ToLookup(p => (Fold(categorySlugById[p.CategoryId]), Fold(p.NameEn))),
            ByName = products.ToLookup(p => Fold(p.NameEn)),
        };
    }

    /// <summary>What the product and variant sections need to know about the rest of the file and the catalog.</summary>
    private sealed record PlanScope(
        ICatalogDbContext Db,
        ProductIndex Products,
        IReadOnlyDictionary<Guid, string> CategorySlugById,
        IReadOnlyDictionary<Guid, string> CollectionNameById,
        Func<string, string?> CategoryProblem,
        Func<string, string?> CollectionProblem,
        CatalogSkuStrategy SkuStrategy,
        CatalogImportMode Mode,
        List<string> Warnings,
        CatalogDuplicateStrategy Strategy,
        IReadOnlyDictionary<(string EntityType, int RowNumber), CatalogDuplicateStrategy> Overrides)
    {
        /// <summary>
        /// What happens to a row that matches an existing record. It is settled before any rule runs: a copy must pass the
        /// rules of a new record, and a skipped row must not count as if it had been applied. A row's own Operation wins.
        /// </summary>
        public CatalogDuplicateStrategy Decide(string entityType, int rowNumber, CatalogImportOperation operation) => operation switch
        {
            CatalogImportOperation.Auto => Overrides.GetValueOrDefault((entityType, rowNumber), Strategy),
            CatalogImportOperation.Skip => CatalogDuplicateStrategy.Skip,
            _ => CatalogDuplicateStrategy.Update,
        };
    }

    private sealed record ProductSection(
        List<CatalogImportPlanRow<ParsedProductRow>> Products,
        List<CatalogImportPlanRow<ParsedOptionGroupRow>> Groups,
        List<CatalogImportPlanRow<ParsedOptionRow>> Options,
        List<CatalogImportPlanRow<ParsedVariantRow>> Variants,
        IReadOnlySet<string> VariantSkus,
        Func<string, bool> ProductExists);

    private static async Task<ProductSection> PlanProductsAsync(
        ParsedCatalogPackage package, IReadOnlyList<ParsedProductRow> products, PlanScope scope, CancellationToken cancellationToken)
    {
        var db = scope.Db;
        var index = scope.Products;
        var existingVariants = await db.ProductVariants.AsNoTracking()
            .Select(v => new ExistingVariant(
                v.Id, v.Sku, v.PriceOverride, v.ComparePrice, v.Status, v.LowStockThreshold, v.ProductId, v.SortOrder, v.DescriptionHtml,
                v.SelectedOptions.Select(o => o.OptionId).ToList()))
            .ToListAsync(cancellationToken);
        existingVariants = await WithContentAsync(existingVariants, scope, cancellationToken);
        var variantBySku = existingVariants
            .GroupBy(v => v.Sku, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var productRows = PlanProductRows(products, scope, variantBySku);

        // Every name a row may call a product by leads to one key: the id of an existing product, or the file's own key for a new one.
        var fileProducts = new Dictionary<string, (string Key, bool Broken, ParsedProductRow Row)>(StringComparer.OrdinalIgnoreCase);
        foreach (var planned in productRows)
        {
            // A copy of an existing product is a product of its own, so its variants in the file go under the copy.
            var entry = (planned.ExistingId is { } id && planned.Status != CatalogImportRowStatus.New ? id.ToString() : $"new:{Fold(planned.Row.ImportKey)}", planned.Status == CatalogImportRowStatus.Invalid, planned.Row);
            foreach (var name in new[] { planned.Row.ImportKey, planned.Row.ParentSku }.Where(n => !string.IsNullOrWhiteSpace(n)))
            {
                fileProducts.TryAdd(name!.Trim(), entry);
            }
        }

        string? ProductKey(string? reference)
        {
            if (string.IsNullOrWhiteSpace(reference))
            {
                return null;
            }

            if (fileProducts.TryGetValue(reference.Trim(), out var inFile) && (!inFile.Broken || !inFile.Key.StartsWith("new:", StringComparison.Ordinal)))
            {
                return inFile.Key;
            }

            return index.Live.Find(reference)?.ToString();
        }

        void ProductMissing(string? reference, List<string> errors, List<CatalogImportFieldIssue> issues)
        {
            if (reference is not null && fileProducts.TryGetValue(reference.Trim(), out var inFile) && inFile.Broken)
            {
                errors.Add(Say($"The row of product '{reference}' has errors.", $"صف المنتج «{reference}» به أخطاء."));
                return;
            }

            errors.Add(index.Deleted.Find(reference) is not null
                ? Say($"Product '{reference}' is deleted. Restore it first, or name another parent.", $"المنتج «{reference}» محذوف. استعده أولًا، أو اكتب منتجًا آخر.")
                : index.Live.IsAmbiguous(reference)
                    ? Say($"'{reference}' matches more than one product. Use its full SKU.", $"«{reference}» ينطبق على أكثر من منتج. اكتب كود SKU كاملًا.")
                    : Say($"Product '{reference}' was not found.", $"المنتج «{reference}» غير موجود."));
            issues.Add(new("ProductImportKey", reference ?? string.Empty, "UnknownProduct"));
        }

        // ---------- option groups and options ----------
        var existingGroups = await db.ProductOptionGroups.AsNoTracking()
            .Select(g => new ExistingGroup(g.Id, g.ProductId, g.ParentOptionId, g.Key, g.DisplayName, g.DisplayNameAr, g.SortOrder, g.IsRequired))
            .ToListAsync(cancellationToken);
        var existingOptions = await db.ProductOptions.AsNoTracking()
            .Select(o => new ExistingOption(o.Id, o.OptionGroupId, o.Value, o.Label, o.LabelAr, o.SortOrder))
            .ToListAsync(cancellationToken);
        var groupById = existingGroups.ToDictionary(g => g.Id);
        var optionById = existingOptions.ToDictionary(o => o.Id);
        var optionsByGroup = existingOptions.ToLookup(o => o.GroupId);

        (string Group, string Value) PairOf(Guid optionId) =>
            optionById.TryGetValue(optionId, out var option) && groupById.TryGetValue(option.GroupId, out var group)
                ? (Fold(group.Key), Fold(option.Value))
                : (string.Empty, string.Empty);

        // A conditional group is told apart from a namesake under another option by the option that reveals it.
        string ParentOf(ExistingGroup group) =>
            group.ParentOptionId is { } optionId && PairOf(optionId) is { Group.Length: > 0 } pair ? $"{pair.Group}={pair.Value}" : string.Empty;

        var groupsByProduct = existingGroups.ToLookup(g => (g.ProductId.ToString(), Fold(g.Key)));
        var knownGroups = existingGroups.Select(g => (g.ProductId.ToString(), Fold(g.Key))).ToHashSet();
        var knownPairs = existingOptions
            .Where(o => groupById.ContainsKey(o.GroupId))
            .Select(o => (groupById[o.GroupId].ProductId.ToString(), Fold(groupById[o.GroupId].Key), Fold(o.Value)))
            .ToHashSet();
        var requiredRoots = existingGroups
            .Where(g => g.ParentOptionId is null && g.IsRequired)
            .GroupBy(g => g.ProductId.ToString())
            .ToDictionary(g => g.Key, g => g.Select(x => Fold(x.Key)).ToHashSet());

        var variants = package.Variants.Select(v => FillParent(v, variantBySku)).ToList();
        // A skipped variant row leaves nothing behind, so the options read from it are left out as well.
        bool Skipped(ParsedVariantRow v) =>
            v.Sku is { Length: > 0 } sku && variantBySku.ContainsKey(sku)
            && scope.Decide("Variant", v.RowNumber, v.Operation) == CatalogDuplicateStrategy.Skip;
        var skippedRows = variants.Where(Skipped).Select(v => v.RowNumber).ToHashSet();
        var skippedProducts = productRows
            .Where(p => p.Status == CatalogImportRowStatus.Skip && p.ExistingId is not null)
            .Select(p => p.ExistingId!.Value.ToString()).ToHashSet();
        var optionInput = WithVariantOptions(
            package.Options.Where(o => !(o.IsDerived && skippedRows.Contains(o.RowNumber))).ToList(),
            variants.Where(v => !Skipped(v)).ToList());
        var optionsInFile = optionInput
            .Select(o => (ProductKey(o.ProductImportKey) ?? string.Empty, Fold(o.GroupKey), Fold(o.Value)))
            .ToHashSet();
        var groupsInFile = package.OptionGroups
            .Select(g => (ProductKey(g.ProductImportKey) ?? string.Empty, Fold(g.Key)))
            .ToHashSet();

        // For each group name of a product, the options that reveal it ("GROUP=VALUE"), or "" when it is always asked.
        var revealedBy = existingGroups
            .GroupBy(g => (g.ProductId.ToString(), Fold(g.Key)))
            .ToDictionary(g => g.Key, g => g.Select(ParentOf).ToHashSet());

        var groupRows = new List<CatalogImportPlanRow<ParsedOptionGroupRow>>();
        var seenGroups = new HashSet<(string, string, string)>();
        foreach (var row in package.OptionGroups)
        {
            var errors = new List<string>();
            var issues = new List<CatalogImportFieldIssue>();
            var key = ProductKey(row.ProductImportKey);
            if (key is null)
            {
                ProductMissing(row.ProductImportKey, errors, issues);
            }

            if (string.IsNullOrWhiteSpace(row.Key))
            {
                errors.Add(Say("GroupKey is required.", "عمود GroupKey مطلوب."));
            }

            TooLong(errors, "GroupKey", row.Key, OptionKeyMaxLength);
            TooLong(errors, "DisplayName", row.DisplayName, OptionLabelMaxLength);
            TooLong(errors, "DisplayNameAr", row.DisplayNameAr, OptionLabelMaxLength);

            var parent = ParsePair(row.ParentKey);
            var existing = key is null ? [] : groupsByProduct[(key, Fold(row.Key))].ToList();
            ExistingGroup? match;
            if (string.IsNullOrWhiteSpace(row.ParentKey))
            {
                match = existing.FirstOrDefault(g => g.ParentOptionId is null) ?? (existing.Count == 1 ? existing[0] : null);
            }
            else if (parent is { } p)
            {
                match = existing.FirstOrDefault(g => ParentOf(g) == $"{Fold(p.Group)}={Fold(p.Value)}");
                if (key is not null && match is null
                    && !knownPairs.Contains((key, Fold(p.Group), Fold(p.Value))) && !optionsInFile.Contains((key, Fold(p.Group), Fold(p.Value))))
                {
                    errors.Add(Say($"Parent variant group '{row.ParentKey}' was not found.", $"مجموعة الخيارات الأم «{row.ParentKey}» غير موجودة."));
                    issues.Add(new("ParentKey", row.ParentKey, "UnknownVariantGroup"));
                }
            }
            else
            {
                // Older sheets name only the parent group, which is enough to recognise a group but not to create one.
                match = existing.FirstOrDefault(g => ParentOf(g).StartsWith(Fold(row.ParentKey) + "=", StringComparison.Ordinal));
                if (key is not null && match is null)
                {
                    errors.Add(knownGroups.Contains((key, Fold(row.ParentKey))) || groupsInFile.Contains((key, Fold(row.ParentKey)))
                        ? Say($"Parent '{row.ParentKey}' must also name the option that reveals this group, e.g. {row.ParentKey}=Value.", $"يجب أن تحدد «{row.ParentKey}» أيضًا القيمة التي تُظهر هذه المجموعة، مثل {row.ParentKey}=Value.")
                        : Say($"Parent variant group '{row.ParentKey}' was not found.", $"مجموعة الخيارات الأم «{row.ParentKey}» غير موجودة."));
                    issues.Add(new("ParentKey", row.ParentKey, "UnknownVariantGroup"));
                }
            }

            if (!seenGroups.Add((key ?? Fold(row.ProductImportKey), Fold(row.Key), Fold(row.ParentKey))))
            {
                errors.Add(Say($"Variant group '{row.Key}' appears more than once for product '{row.ProductImportKey}'.", $"مجموعة الخيارات «{row.Key}» مكررة للمنتج «{row.ProductImportKey}»."));
                issues.Add(new("GroupKey", row.Key, "DuplicateVariantGroup"));
            }

            if (errors.Count > 0)
            {
                groupRows.Add(new(row, CatalogImportRowStatus.Invalid, null, errors, issues));
                continue;
            }

            if (skippedProducts.Contains(key!))
            {
                groupRows.Add(new(row, CatalogImportRowStatus.Skip, match?.Id, [], [], []));
                continue;
            }

            if (match is null)
            {
                revealedBy.TryAdd((key!, Fold(row.Key)), []);
                revealedBy[(key!, Fold(row.Key))].Add(parent is { } reveal ? $"{Fold(reveal.Group)}={Fold(reveal.Value)}" : string.Empty);
            }

            if (row.IsRequired && string.IsNullOrWhiteSpace(row.ParentKey) && match is null)
            {
                requiredRoots.TryAdd(key!, []);
                requiredRoots[key!].Add(Fold(row.Key));
            }

            var changes = new List<CatalogImportChange>();
            if (match is not null && !row.IsDerived)
            {
                Changed(changes, "DisplayName", match.DisplayName, NullIfBlank(row.DisplayName));
                Changed(changes, "DisplayNameAr", match.DisplayNameAr, row.DisplayNameAr);
                Changed(changes, "SortOrder", match.SortOrder.ToString(), row.SortOrder?.ToString());
                Changed(changes, "IsRequired", match.IsRequired.ToString(), row.IsRequired.ToString());
            }

            groupRows.Add(new(row, StatusOf(match is not null, changes), match?.Id, [], [], changes));
        }

        OrderAsListed(groupRows, existingGroups.ToDictionary(g => g.Id), ProductKey);

        var validGroups = groupRows.Where(g => g.Status != CatalogImportRowStatus.Invalid)
            .Select(g => (ProductKey(g.Row.ProductImportKey)!, Fold(g.Row.Key)))
            .Concat(knownGroups)
            .ToHashSet();

        var optionRows = new List<CatalogImportPlanRow<ParsedOptionRow>>();
        var seenOptions = new HashSet<(string, string, string)>();
        var validPairs = new HashSet<(string, string, string)>(knownPairs);
        foreach (var row in optionInput)
        {
            var errors = new List<string>();
            var issues = new List<CatalogImportFieldIssue>();
            var key = ProductKey(row.ProductImportKey);
            if (key is null)
            {
                ProductMissing(row.ProductImportKey, errors, issues);
            }
            else if (!validGroups.Contains((key, Fold(row.GroupKey))))
            {
                errors.Add(Say($"Variant group '{row.GroupKey}' was not found.", $"مجموعة الخيارات «{row.GroupKey}» غير موجودة."));
                issues.Add(new("GroupKey", row.GroupKey, "UnknownVariantGroup"));
            }

            if (string.IsNullOrWhiteSpace(row.Value))
            {
                errors.Add(Say("Value is required.", "عمود Value مطلوب."));
            }

            TooLong(errors, "Value", row.Value, OptionKeyMaxLength);
            TooLong(errors, "Label", row.Label, OptionLabelMaxLength);
            TooLong(errors, "LabelAr", row.LabelAr, OptionLabelMaxLength);
            if (!seenOptions.Add((key ?? Fold(row.ProductImportKey), Fold(row.GroupKey), Fold(row.Value))))
            {
                errors.Add(Say($"Variant option '{row.Value}' appears more than once for product '{row.ProductImportKey}'.", $"القيمة «{row.Value}» مكررة للمنتج «{row.ProductImportKey}»."));
                issues.Add(new("Value", row.Value, "DuplicateVariantOption"));
            }

            if (errors.Count > 0)
            {
                optionRows.Add(new(row, CatalogImportRowStatus.Invalid, null, errors, issues));
                continue;
            }

            validPairs.Add((key!, Fold(row.GroupKey), Fold(row.Value)));
            if (!row.IsDerived && skippedProducts.Contains(key!))
            {
                optionRows.Add(new(row, CatalogImportRowStatus.Skip, null, [], [], []));
                continue;
            }

            var match = groupsByProduct[(key!, Fold(row.GroupKey))]
                .SelectMany(g => optionsByGroup[g.Id])
                .FirstOrDefault(o => Fold(o.Value) == Fold(row.Value));
            var changes = new List<CatalogImportChange>();
            if (match is not null && !row.IsDerived)
            {
                Changed(changes, "Label", match.Label, NullIfBlank(row.Label));
                Changed(changes, "LabelAr", match.LabelAr, row.LabelAr);
                Changed(changes, "SortOrder", match.SortOrder.ToString(), row.SortOrder?.ToString());
            }

            optionRows.Add(new(row, StatusOf(match is not null, changes), match?.Id, [], [], changes));
        }

        var variantRows = PlanVariantRows(
            variants, scope, variantBySku, existingVariants, ProductKey, ProductMissing, PairOf, validGroups, validPairs, requiredRoots, revealedBy, fileProducts);
        CheckActivation(productRows, variantRows, existingVariants, ProductKey, id => index.ById[id].Price);

        return new ProductSection(
            productRows, groupRows, optionRows, variantRows,
            variantBySku.Keys.Concat(variantRows.Where(v => v.Status != CatalogImportRowStatus.Invalid && !string.IsNullOrWhiteSpace(v.Row.Sku)).Select(v => v.Row.Sku!))
                .ToHashSet(StringComparer.OrdinalIgnoreCase),
            reference => ProductKey(reference) is not null);
    }

    private static List<CatalogImportPlanRow<ParsedProductRow>> PlanProductRows(
        IReadOnlyList<ParsedProductRow> rows, PlanScope scope, IReadOnlyDictionary<string, ExistingVariant> variantBySku)
    {
        var index = scope.Products;
        var result = new List<CatalogImportPlanRow<ParsedProductRow>>();
        var skusInFile = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var staysDraft = 0;
        var uncategorized = 0;
        var lookalikes = new List<string>();

        foreach (var original in rows)
        {
            var row = original;
            var errors = new List<string>();
            var issues = new List<CatalogImportFieldIssue>();
            var found = index.Match(row);
            var decision = scope.Decide("Product", row.RowNumber, row.Operation);
            if (found is not null && decision == CatalogDuplicateStrategy.Skip)
            {
                result.Add(new(row, CatalogImportRowStatus.Skip, found.Id, [], [], []));
                continue;
            }

            var existing = decision == CatalogDuplicateStrategy.Rename ? null : found;
            var hasSku = !string.IsNullOrWhiteSpace(row.ParentSku);

            InvalidOperation(errors, row.InvalidOperation);
            if (string.IsNullOrWhiteSpace(row.NameEn) && existing is null)
            {
                errors.Add(Say("NameEn is required.", "الاسم الإنجليزي (NameEN) مطلوب."));
            }

            if ((row.NameEn ?? string.Empty).Length > ProductNameMaxLength || (row.NameAr ?? string.Empty).Length > ProductNameMaxLength)
            {
                errors.Add(Say($"Product names must be {ProductNameMaxLength} characters or fewer.", $"يجب ألا يزيد اسم المنتج على {ProductNameMaxLength} حرف."));
            }

            TooLong(errors, "SKU", row.ParentSku, SkuMaxLength);
            TooLong(errors, "AdditionalDescription", row.AdditionalDescriptionEn, AdditionalDescriptionMaxLength);
            TooLong(errors, "AdditionalDescription (Arabic)", row.AdditionalDescriptionAr, AdditionalDescriptionMaxLength);

            if (row.Price is < 0)
            {
                errors.Add(Say("Price must not be negative.", "لا يمكن أن يكون السعر سالبًا."));
            }
            else if (row.Price > ProductPublishGuard.MaxPrice)
            {
                errors.Add(Say($"Price must not exceed {ProductPublishGuard.MaxPrice:N0}.", $"يجب ألا يزيد السعر على {ProductPublishGuard.MaxPrice:N0}."));
            }

            if (row.StockQuantity < 0)
            {
                errors.Add(Say("StockQuantity must not be negative.", "لا يمكن أن يكون StockQuantity سالبًا."));
            }
            else if (row.StockQuantity > ProductStockMaxQuantity)
            {
                errors.Add(Say($"StockQuantity must not exceed {ProductStockMaxQuantity:N0}.", $"يجب ألا يزيد StockQuantity على {ProductStockMaxQuantity:N0}."));
            }

            UnknownClearFields(errors, row.ClearFields, ProductClearFields);
            errors.AddRange(row.Limits?.Problems ?? []);

            ProductStatus? wanted = null;
            if (!string.IsNullOrWhiteSpace(row.Status))
            {
                if (Enum.TryParse<ProductStatus>(row.Status, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
                {
                    wanted = parsed;
                    if (existing is not null && StatusProblem(existing.Status, parsed) is { } problem)
                    {
                        errors.Add(problem);
                    }
                }
                else
                {
                    errors.Add(Say("Status must be Draft, Active, Inactive or Archived.", "يجب أن تكون الحالة Draft أو Active أو Inactive أو Archived."));
                }
            }

            if (!string.IsNullOrWhiteSpace(row.CategorySlug) && scope.CategoryProblem(row.CategorySlug) is { } categoryProblem)
            {
                errors.Add(categoryProblem);
                issues.Add(new("CategorySlug", row.CategorySlug, "UnknownCategory"));
            }

            foreach (var slug in row.AdditionalCategorySlugs)
            {
                if (scope.CategoryProblem(slug) is { } additionalProblem)
                {
                    errors.Add(Say($"Additional category: {additionalProblem}", $"فئة إضافية: {additionalProblem}"));
                    issues.Add(new("AdditionalCategorySlugs", slug, "UnknownCategory"));
                }
            }

            foreach (var name in row.CollectionNames ?? [])
            {
                if (scope.CollectionProblem(name) is { } collectionProblem)
                {
                    errors.Add(collectionProblem);
                    issues.Add(new("CollectionNames", name, "UnknownCollection"));
                }
            }

            if (hasSku)
            {
                if (!skusInFile.Add(row.ParentSku!))
                {
                    errors.Add(Say($"Parent SKU '{row.ParentSku}' appears more than once in the file.", $"كود المنتج «{row.ParentSku}» مكرر في الملف."));
                    issues.Add(new("SKU", row.ParentSku!, "DuplicateSku"));
                }

                if (existing is null && index.Live.IsAmbiguous(row.ParentSku))
                {
                    errors.Add(Say($"'{row.ParentSku}' matches more than one product. Use its full SKU.", $"«{row.ParentSku}» ينطبق على أكثر من منتج. اكتب كود SKU كاملًا."));
                }
                else if (existing is null && index.Deleted.Find(row.ParentSku) is not null)
                {
                    errors.Add(Say($"SKU '{row.ParentSku}' belongs to a deleted product. Restore that product to update it, or use another SKU.", $"كود SKU «{row.ParentSku}» لمنتج محذوف. استعد المنتج لتعديله، أو استخدم كودًا آخر."));
                    issues.Add(new("SKU", row.ParentSku!, "DeletedSku"));
                }
                else if (existing is null && variantBySku.ContainsKey(row.ParentSku!))
                {
                    errors.Add(Say($"SKU '{row.ParentSku}' belongs to a variant. Set RecordType to Variant to update it.", $"كود SKU «{row.ParentSku}» لخيار وليس لمنتج. اكتب Variant في عمود RecordType لتعديله."));
                    issues.Add(new("SKU", row.ParentSku!, "DuplicateSku"));
                }

                if (row.Operation == CatalogImportOperation.Create && existing is not null)
                {
                    errors.Add(Say($"Parent SKU '{row.ParentSku}' already exists; Create was requested, so the row was skipped.", $"كود المنتج «{row.ParentSku}» موجود بالفعل، والصف يطلب Create، لذلك تم تخطيه."));
                }

                if (row.Operation is CatalogImportOperation.Update or CatalogImportOperation.Move or CatalogImportOperation.Replace && existing is null)
                {
                    errors.Add(Say($"Parent SKU '{row.ParentSku}' was not found; {row.Operation} requires an existing parent.", $"كود المنتج «{row.ParentSku}» غير موجود، والعملية {row.Operation} تحتاج منتجًا موجودًا."));
                    issues.Add(new("SKU", row.ParentSku!, "UnknownParentSku"));
                }
            }
            else if (found is null && string.IsNullOrWhiteSpace(row.CategorySlug) && index.ByName[Fold(row.NameEn)].Take(3).ToList() is { Count: > 0 } named)
            {
                errors.Add(
                    Say($"A product called '{row.NameEn}' already exists. Add its SKU to update it ({string.Join(", ", named.Select(p => p.ParentSku ?? CatalogProductLookup.ShortCode(p.Id)))}), or a new SKU to create another.", $"يوجد منتج بالاسم «{row.NameEn}». اكتب كود SKU الخاص به لتعديله ({string.Join(", ", named.Select(p => p.ParentSku ?? CatalogProductLookup.ShortCode(p.Id)))})، أو كودًا جديدًا لإنشاء منتج آخر."));
            }

            ModeProblem(errors, scope.Mode, existing is not null, Say($"Product '{row.ParentSku ?? row.NameEn}'", $"المنتج «{row.ParentSku ?? row.NameEn}»"));

            if (errors.Count > 0)
            {
                result.Add(new(row, CatalogImportRowStatus.Invalid, found?.Id, errors, issues));
                continue;
            }

            if (existing is null)
            {
                if (wanted is ProductStatus.Active or ProductStatus.Inactive)
                {
                    staysDraft++;
                    row = row with { Status = null };
                }

                if (string.IsNullOrWhiteSpace(row.CategorySlug))
                {
                    uncategorized++;
                    row = row with { CategorySlug = CatalogImportLookupResolver.DefaultCategorySlug };
                }

                if (found is null && index.ByName[Fold(row.NameEn)].FirstOrDefault() is { } lookalike)
                {
                    lookalikes.Add($"'{row.NameEn}' ({lookalike.ParentSku ?? CatalogProductLookup.ShortCode(lookalike.Id)})");
                }

                result.Add(new(row with { NewLimits = row.Limits?.On(ParsedLimits.Unlimited) }, CatalogImportRowStatus.New, found?.Id, [], []));
                continue;
            }

            var changes = ProductChanges(row, existing, scope);
            var limits = CatalogImportText.Names(row.ClearFields, ParsedLimits.Field) ? ParsedLimits.Unlimited : existing.Limits;
            limits = row.Limits?.On(limits) ?? limits;
            if (limits != existing.Limits)
            {
                row = row with { NewLimits = limits };
                changes.AddRange(ParsedLimits.Changes(existing.Limits, limits));
            }

            result.Add(new(row, StatusOf(true, changes), existing.Id, [], [], changes));
        }

        if (staysDraft > 0)
        {
            scope.Warnings.Add(Say($"{staysDraft} new product(s) ask for another status but are created as Draft: publish them after checking them.", $"عدد المنتجات الجديدة التي تطلب حالة أخرى لكنها ستُنشأ كمسودة (Draft): {staysDraft}. انشرها بعد مراجعتها."));
        }

        if (uncategorized > 0)
        {
            scope.Warnings.Add(Say($"{uncategorized} new product(s) have no PrimaryCategory and go under Uncategorized.", $"عدد المنتجات الجديدة بلا PrimaryCategory والتي ستوضع تحت «غير مصنف»: {uncategorized}."));
        }

        if (lookalikes.Count > 0)
        {
            scope.Warnings.Add(
                Say($"{lookalikes.Count} new product(s) have the name of an existing one, so they may be duplicates: {string.Join(", ", lookalikes.Take(5))}{(lookalikes.Count > 5 ? "…" : ".")}", $"عدد المنتجات الجديدة التي تحمل اسم منتج موجود وقد تكون مكررة: {lookalikes.Count}. {string.Join(", ", lookalikes.Take(5))}{(lookalikes.Count > 5 ? "…" : ".")}"));
        }

        return result;
    }

    private static List<CatalogImportChange> ProductChanges(ParsedProductRow row, ExistingProduct existing, PlanScope scope)
    {
        var changes = new List<CatalogImportChange>();
        Changed(changes, "NameEn", existing.NameEn, NullIfBlank(row.NameEn));
        Changed(changes, "NameAr", existing.NameAr, row.NameAr);
        Changed(changes, "DescriptionEn", existing.DescriptionEn, row.DescriptionEn);
        Changed(changes, "DescriptionAr", existing.DescriptionAr, row.DescriptionAr);
        Changed(changes, "AdditionalDescriptionEn", existing.AdditionalDescriptionEn, row.AdditionalDescriptionEn);
        Changed(changes, "AdditionalDescriptionAr", existing.AdditionalDescriptionAr, row.AdditionalDescriptionAr);
        if (row.Price is { } price && price != existing.Price)
        {
            changes.Add(new("Price", existing.Price.ToString(), price.ToString()));
        }

        var oldCategory = scope.CategorySlugById.GetValueOrDefault(existing.CategoryId);
        if (!string.IsNullOrWhiteSpace(row.CategorySlug) && !string.Equals(oldCategory, row.CategorySlug, StringComparison.OrdinalIgnoreCase))
        {
            changes.Add(new("Category", oldCategory, row.CategorySlug));
        }

        // The primary category is never repeated among the additional ones, whichever of the two the sheet changes.
        var primary = string.IsNullOrWhiteSpace(row.CategorySlug) ? oldCategory : row.CategorySlug;
        ListChanged(
            changes, "AdditionalCategories",
            existing.AdditionalCategoryIds.Select(id => scope.CategorySlugById.GetValueOrDefault(id, id.ToString())),
            row.AdditionalCategorySlugs.Where(s => !string.Equals(s, primary, StringComparison.OrdinalIgnoreCase)).ToList(),
            row.AdditionalCategorySlugs.Count > 0,
            CatalogImportText.Names(row.ClearFields, "AdditionalCategories"));
        ListChanged(
            changes, "InternalCategories",
            existing.CollectionIds.Select(id => scope.CollectionNameById.GetValueOrDefault(id, id.ToString())),
            row.CollectionNames ?? [],
            row.CollectionNames is { Count: > 0 },
            CatalogImportText.Names(row.ClearFields, "InternalCategories"));

        Changed(changes, "Status", existing.Status.ToString(), row.Status, ignoreCase: true);
        Changed(changes, "SortOrder", existing.SortOrder.ToString(), row.SortOrder?.ToString());
        if (CatalogImportText.Names(row.ClearFields, "Description") && (existing.DescriptionEn.Length > 0 || existing.DescriptionAr.Length > 0))
        {
            changes.Add(new("Description", existing.DescriptionEn, null));
        }

        if (CatalogImportText.Names(row.ClearFields, "AdditionalDescription")
            && (existing.AdditionalDescriptionEn is not null || existing.AdditionalDescriptionAr is not null))
        {
            changes.Add(new("AdditionalDescription", existing.AdditionalDescriptionEn, null));
        }

        return changes;
    }

    /// <summary>"Description" names the variant's own description; for a variant without one it still means the text shown with its option, as it always has.</summary>
    public static bool ClearsOptionText(ParsedVariantRow row, string? ownDescription) =>
        CatalogImportText.Names(row.ClearFields, "AdditionalDescription") || (ownDescription is null && CatalogImportText.Names(row.ClearFields, "Description"));

    /// <summary>Adds what each variant says about itself. Few do, so only those are read.</summary>
    private static async Task<List<ExistingVariant>> WithContentAsync(List<ExistingVariant> variants, PlanScope scope, CancellationToken cancellationToken)
    {
        var own = await scope.Db.ProductVariants.AsNoTracking()
            .Where(v => v.NameEn != null || v.NameAr != null || v.DescriptionEn != null || v.DescriptionAr != null || v.AdditionalDescriptionAr != null
                || v.ImageUrl != null || v.CategoryId != null || v.HasOwnCategories || v.HasOwnCollections || v.HasOwnLimits)
            .Select(v => new
            {
                v.Id, v.NameEn, v.NameAr, v.DescriptionEn, v.DescriptionAr, v.AdditionalDescriptionAr, v.ImageUrl, v.CategoryId, v.HasOwnCategories, v.HasOwnCollections, v.HasOwnLimits,
                Limits = new EffectiveLimits(v.MaxQuantityPerOrder, v.MaxQuantityPerUserPerDay, v.RequiresManualReview, v.ExemptMembersFromPurchaseLimits),
                Categories = v.Categories.Select(c => c.CategoryId).ToList(),
                Collections = v.Collections.Select(c => c.CollectionId).ToList(),
            })
            .ToDictionaryAsync(v => v.Id, cancellationToken);
        return own.Count == 0 ? variants : variants.Select(v => !own.TryGetValue(v.Id, out var o) ? v : v with
        {
            Content = new(
                o.NameEn, o.NameAr, o.DescriptionEn, o.DescriptionAr, o.AdditionalDescriptionAr, o.ImageUrl,
                o.CategoryId is { } category ? scope.CategorySlugById.GetValueOrDefault(category, category.ToString()) : null,
                o.HasOwnCategories ? o.Categories.Select(id => scope.CategorySlugById.GetValueOrDefault(id, id.ToString())).ToList() : null,
                o.HasOwnCollections ? o.Collections.Select(id => scope.CollectionNameById.GetValueOrDefault(id, id.ToString())).ToList() : null,
                o.HasOwnLimits ? o.Limits : null),
        }).ToList();
    }

    private static List<CatalogImportPlanRow<ParsedVariantRow>> PlanVariantRows(
        IReadOnlyList<ParsedVariantRow> rows,
        PlanScope scope,
        IReadOnlyDictionary<string, ExistingVariant> variantBySku,
        IReadOnlyList<ExistingVariant> existingVariants,
        Func<string?, string?> productKey,
        Action<string?, List<string>, List<CatalogImportFieldIssue>> productMissing,
        Func<Guid, (string Group, string Value)> pairOf,
        IReadOnlySet<(string, string)> validGroups,
        IReadOnlySet<(string, string, string)> validPairs,
        IReadOnlyDictionary<string, HashSet<string>> requiredRoots,
        IReadOnlyDictionary<(string, string), HashSet<string>> revealedBy,
        IReadOnlyDictionary<string, (string Key, bool Broken, ParsedProductRow Row)> fileProducts)
    {
        var index = scope.Products;
        var result = new List<CatalogImportPlanRow<ParsedVariantRow>>();
        var skusInFile = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var combinations = new List<(int Row, string Product, string Combination, bool Checked)>();
        var leaving = new HashSet<Guid>();
        var membershipLinks = 0;
        var staysDraft = 0;
        var unsavedNames = 0;

        foreach (var original in rows)
        {
            var row = original;
            var errors = new List<string>();
            var issues = new List<CatalogImportFieldIssue>();
            var hasSku = !string.IsNullOrWhiteSpace(row.Sku);
            var found = hasSku && scope.SkuStrategy != CatalogSkuStrategy.AutoGenerate ? variantBySku.GetValueOrDefault(row.Sku!) : null;
            var decision = scope.Decide("Variant", row.RowNumber, row.Operation);
            if (found is not null)
            {
                issues.Add(new("Sku", row.Sku!, "DuplicateSku")); // lets the admin choose Update / Generate new / Skip for this row
                if (decision == CatalogDuplicateStrategy.Skip)
                {
                    result.Add(new(row, CatalogImportRowStatus.Skip, found.Id, [], issues, []));
                    continue;
                }
            }

            var existing = decision == CatalogDuplicateStrategy.Rename ? null : found;

            InvalidOperation(errors, row.InvalidOperation);
            if (!hasSku && scope.SkuStrategy == CatalogSkuStrategy.UseImportedSku)
            {
                errors.Add(Say("Sku is required.", "كود SKU مطلوب."));
            }

            TooLong(errors, "SKU", row.Sku, SkuMaxLength);
            if (hasSku && !skusInFile.Add(row.Sku!))
            {
                errors.Add(Say($"Variant SKU '{row.Sku}' appears more than once in the file.", $"كود الخيار «{row.Sku}» مكرر في الملف."));
                issues.Add(new("Sku", row.Sku!, "DuplicateSku"));
            }

            if (existing is null && hasSku && index.Live.Find(row.Sku) is not null)
            {
                errors.Add(Say($"SKU '{row.Sku}' belongs to a product. Set RecordType to Parent to update it.", $"كود SKU «{row.Sku}» لمنتج وليس لخيار. اكتب Parent في عمود RecordType لتعديله."));
                issues.Add(new("Sku", row.Sku!, "DuplicateSku"));
            }

            var target = productKey(row.ProductImportKey);
            var orphaned = existing is not null && !index.ById.ContainsKey(existing.ProductId);
            if (orphaned && (target is null || row.Operation != CatalogImportOperation.Move))
            {
                errors.Add(
                    Say($"SKU '{row.Sku}' belongs to a variant of a deleted product. Restore that product, or set Operation to Move to place the variant under the ParentSKU of this row.", $"كود SKU «{row.Sku}» لخيار تابع لمنتج محذوف. استعد المنتج، أو اكتب Move في عمود Operation لنقل الخيار إلى المنتج المكتوب في ParentSKU."));
                issues.Add(new("Sku", row.Sku!, "DeletedSku"));
            }
            else if (string.IsNullOrWhiteSpace(row.ProductImportKey))
            {
                errors.Add(Say("ParentSKU is required for a new variant.", "عمود ParentSKU مطلوب للخيار الجديد."));
            }
            else if (target is null)
            {
                productMissing(row.ProductImportKey, errors, issues);
            }

            var moving = existing is not null && target is not null && target != existing.ProductId.ToString();
            if (moving && row.Operation == CatalogImportOperation.Update)
            {
                errors.Add(Say($"Variant '{row.Sku}' belongs to another parent. Set Operation to Move to move it.", $"الخيار «{row.Sku}» تابع لمنتج آخر. اكتب Move في عمود Operation لنقله."));
            }

            if (row.PriceOverride is < 0)
            {
                errors.Add(Say("PriceOverride must not be negative.", "لا يمكن أن يكون PriceOverride سالبًا."));
            }

            if (row.ComparePrice is < 0)
            {
                errors.Add(Say("ComparePrice must not be negative.", "لا يمكن أن يكون ComparePrice سالبًا."));
            }

            if (row.PriceOverride > ProductPublishGuard.MaxPrice || row.ComparePrice > ProductPublishGuard.MaxPrice)
            {
                errors.Add(Say($"Prices must not exceed {ProductPublishGuard.MaxPrice:N0}.", $"يجب ألا تزيد الأسعار على {ProductPublishGuard.MaxPrice:N0}."));
            }

            if (row.LowStockThreshold < 0)
            {
                errors.Add(Say("LowStockThreshold must not be negative.", "لا يمكن أن يكون LowStockThreshold سالبًا."));
            }

            UnknownClearFields(errors, row.ClearFields, VariantClearFields);
            errors.AddRange(row.Limits?.Problems ?? []);
            if (row.Content is { } stated)
            {
                CheckVariantContent(stated, scope, errors, issues);
            }

            if (row.Operation == CatalogImportOperation.Create && existing is not null)
            {
                errors.Add(Say($"Variant SKU '{row.Sku}' already exists; Create was requested, so the row was skipped.", $"كود الخيار «{row.Sku}» موجود بالفعل، والصف يطلب Create، لذلك تم تخطيه."));
            }

            if (row.Operation is CatalogImportOperation.Update or CatalogImportOperation.Move or CatalogImportOperation.Replace or CatalogImportOperation.Skip && existing is null)
            {
                errors.Add(Say($"Variant SKU '{row.Sku}' was not found; {row.Operation} requires an existing variant.", $"كود الخيار «{row.Sku}» غير موجود، والعملية {row.Operation} تحتاج خيارًا موجودًا."));
            }

            ModeProblem(errors, scope.Mode, existing is not null, Say($"Variant '{row.Sku}'", $"الخيار «{row.Sku}»"));

            // ---------- the options the variant ends up with ----------
            var picked = PickedOptions(row, target, validPairs, errors, issues);
            var current = existing?.OptionIds.Select(pairOf).Where(p => p.Group.Length > 0).Distinct().ToList() ?? [];
            var clearing = CatalogImportText.Names(row.ClearFields, "VariantOptions");
            var replacing = clearing || row.ReplaceOptions || row.Operation == CatalogImportOperation.Replace;
            List<(string Group, string Value)> final;
            if (existing is null || replacing || (moving && picked.Count > 0))
            {
                final = picked;
            }
            else if (moving)
            {
                final = current.Where(p => validGroups.Contains((target!, p.Group))).ToList();
                if (final.Count < current.Count && validGroups.Any(g => g.Item1 == target))
                {
                    errors.Add(Say("VariantOptions is required: the new parent does not have the same option groups.", "عمود VariantOptions مطلوب: المنتج الجديد ليست له نفس مجموعات الخيارات."));
                }
            }
            else
            {
                final = current.Where(c => picked.All(p => p.Group != c.Group)).Concat(picked).ToList();
            }

            var optionsChanged = existing is null || moving || !final.ToHashSet().SetEquals(current);
            if (optionsChanged && final.Count > 0 && target is not null && requiredRoots.TryGetValue(target, out var required)
                && required.Where(g => final.All(p => p.Group != g)).ToList() is { Count: > 0 } missing && errors.Count == 0)
            {
                errors.Add(Say($"VariantOptions must give a value for: {string.Join(", ", missing.Select(m => m.ToLowerInvariant()))}.", $"يجب أن يحدد VariantOptions قيمة لكل من: {string.Join(", ", missing.Select(m => m.ToLowerInvariant()))}."));
            }

            if (optionsChanged && target is not null && errors.Count == 0)
            {
                foreach (var (group, value) in final)
                {
                    if (revealedBy.TryGetValue((target, group), out var reveals) && !reveals.Contains(string.Empty)
                        && !final.Any(p => reveals.Contains($"{p.Group}={p.Value}")))
                    {
                        errors.Add(
                            Say($"Option '{group}={value}' only applies when {string.Join(" or ", reveals.Order(StringComparer.Ordinal))} is chosen. Correct VariantOptions, and set ReplaceOptions to Yes if the variant should drop its old options.", $"القيمة «{group}={value}» لا تنطبق إلا عند اختيار {string.Join(" أو ", reveals.Order(StringComparer.Ordinal))}. صحّح VariantOptions، واكتب Yes في ReplaceOptions إذا كان الخيار سيترك قيمه القديمة."));
                    }
                }
            }

            // ---------- status ----------
            var product = Guid.TryParse(target, out var knownProduct) ? index.ById.GetValueOrDefault(knownProduct) : null;
            var fileProduct = row.ProductImportKey is { Length: > 0 } reference && fileProducts.TryGetValue(reference.Trim(), out var inFile) ? inFile.Row : null;
            var targetPrice = fileProduct?.Price ?? (Guid.TryParse(target, out var targetId) ? index.ById.GetValueOrDefault(targetId)?.Price : null);
            var ownPrice = row.PriceOverride ?? existing?.PriceOverride
                ?? (moving ? index.ById.GetValueOrDefault(existing!.ProductId)?.Price : null) ?? targetPrice;
            if (!string.IsNullOrWhiteSpace(row.Status))
            {
                if (!Enum.TryParse<ProductVariantStatus>(row.Status, ignoreCase: true, out var wanted) || !Enum.IsDefined(wanted))
                {
                    errors.Add(Say("Status must be Draft, Active, Inactive or Archived.", "يجب أن تكون الحالة Draft أو Active أو Inactive أو Archived."));
                }
                else if (existing is null)
                {
                    if (wanted == ProductVariantStatus.Active && ownPrice is not > 0)
                    {
                        staysDraft++;
                        row = row with { Status = null };
                    }
                }
                else if (VariantStatusProblem(existing.Status, wanted, ownPrice) is { } problem)
                {
                    errors.Add(problem);
                }
            }

            if (errors.Count > 0)
            {
                result.Add(new(row, CatalogImportRowStatus.Invalid, found?.Id, errors, issues));
                continue;
            }

            membershipLinks += row.MembershipPlanId is not null && existing is null ? 1 : 0;
            if (final.Count == 0 && optionsChanged)
            {
                scope.Warnings.Add(Say($"Variant '{row.Sku}': no selected options; the row was imported without variant options.", $"الخيار «{row.Sku}»: لا توجد قيم محددة، لذلك يُستورد الصف بدونها."));
            }

            var archived = (row.Status ?? existing?.Status.ToString())?.Equals("Archived", StringComparison.OrdinalIgnoreCase) == true;
            if (!archived)
            {
                combinations.Add((result.Count, target!, Combination(final), optionsChanged));
            }

            var contentChanges = new List<CatalogImportChange>();
            if (row.Content is { } content && NameIsLost(content, [fileProduct?.NameEn, product?.NameEn], (row.SelectedOptionPairs ?? []).Select(p => p.Value).ToList()))
            {
                unsavedNames++;
            }

            var follows = Inherited(fileProduct, product, scope);
            row = row with
            {
                Content = ContentChanges(row.Content ?? new(), existing is null ? null : row.ClearFields, existing?.Content ?? ExistingContent.Empty, follows, contentChanges),
                NewLimits = LimitChanges(row, existing?.Content.Limits, follows.Limits, contentChanges),
            };
            if (existing is null)
            {
                result.Add(new(row, CatalogImportRowStatus.New, found?.Id, [], issues));
                continue;
            }

            leaving.Add(existing.Id);
            var changes = new List<CatalogImportChange>();
            if (moving)
            {
                var from = index.ById.GetValueOrDefault(existing.ProductId);
                var to = Guid.TryParse(target, out var toId) ? index.ById.GetValueOrDefault(toId) : null;
                changes.Add(new("ParentSku", from?.ParentSku ?? from?.NameEn, to?.ParentSku ?? fileProduct?.ParentSku ?? row.ProductImportKey));
            }

            if (row.PriceOverride is { } price && existing.PriceOverride != price)
            {
                changes.Add(new("PriceOverride", existing.PriceOverride?.ToString(), price.ToString()));
            }

            if (row.ComparePrice is { } compare && existing.ComparePrice != compare)
            {
                changes.Add(new("ComparePrice", existing.ComparePrice?.ToString(), compare.ToString()));
            }

            Changed(changes, "Status", existing.Status.ToString(), row.Status, ignoreCase: true);
            Changed(changes, "SortOrder", existing.SortOrder.ToString(), row.SortOrder?.ToString());
            Changed(changes, "LowStockThreshold", existing.LowStockThreshold.ToString(), row.LowStockThreshold?.ToString());
            if (row.Description is { } description && !CatalogImportText.SameHtml(existing.DescriptionHtml, description))
            {
                changes.Add(new("Description", existing.DescriptionHtml, description));
            }

            changes.AddRange(contentChanges);
            if (ClearsOptionText(row, existing.Content.DescriptionEn ?? existing.Content.DescriptionAr) && existing.DescriptionHtml is not null)
            {
                changes.Add(new("Description", existing.DescriptionHtml, null));
            }

            if (!final.ToHashSet().SetEquals(current) || row.Operation == CatalogImportOperation.Replace)
            {
                changes.Add(new("Options", OptionsText(current), OptionsText(final)));
            }

            var status = moving ? CatalogImportRowStatus.Move
                : row.Operation == CatalogImportOperation.Replace || (replacing && changes.Any(c => c.Field == "Options")) ? CatalogImportRowStatus.Replace
                : StatusOf(true, changes);
            result.Add(new(row, status, existing.Id, [], issues, changes));
        }

        // ---------- two sellable variants of one product may not offer the same choice, whichever order the rows come in ----------
        var owners = existingVariants
            .Where(v => !leaving.Contains(v.Id) && v.Status != ProductVariantStatus.Archived)
            .GroupBy(v => (v.ProductId.ToString(), Combination(v.OptionIds.Select(pairOf).Where(p => p.Group.Length > 0).Distinct())))
            .ToDictionary(g => g.Key, g => g.First().Sku);
        foreach (var (_, product, combination, _) in combinations.Where(c => !c.Checked))
        {
            owners.TryAdd((product, combination), Say("another row of this file", "صف آخر في هذا الملف"));
        }

        foreach (var (row, product, combination, _) in combinations.Where(c => c.Checked))
        {
            var planned = result[row];
            if (owners.TryAdd((product, combination), planned.Row.Sku ?? Say("another row of this file", "صف آخر في هذا الملف")))
            {
                continue;
            }

            result[row] = planned with
            {
                Status = CatalogImportRowStatus.Invalid,
                Errors = [Say($"Duplicate variant combination for product '{planned.Row.ProductImportKey}': '{owners[(product, combination)]}' already uses it.", $"نفس القيم مستخدمة في خيار آخر للمنتج «{planned.Row.ProductImportKey}»: «{owners[(product, combination)]}».")],
            };
        }

        if (membershipLinks > 0)
        {
            scope.Warnings.Add(Say($"{membershipLinks} variant(s): membership plan link was not migrated — reassign it manually.", $"عدد الخيارات التي لم يُنقل ربطها بخطة العضوية: {membershipLinks}. اربطها يدويًا."));
        }

        if (staysDraft > 0)
        {
            scope.Warnings.Add(Say($"{staysDraft} new variant(s) ask to be Active but have no price yet, so they are created as Draft.", $"عدد الخيارات الجديدة التي تطلب Active وليس لها سعر بعد، لذلك ستُنشأ كمسودة (Draft): {staysDraft}."));
        }

        if (unsavedNames > 0)
        {
            scope.Warnings.Add(
                Say($"{unsavedNames} variant row(s) have a NameEN that is not the name built from their options; it is not saved. To give a variant a name of its own, write NameEN (or NameAR) in its OwnFields column.", $"عدد صفوف الخيارات التي بها NameEN مختلف عن الاسم المكوّن من القيم، ولن يُحفظ: {unsavedNames}. لإعطاء الخيار اسمًا خاصًا به، اكتب NameEN (أو NameAR) في عمود OwnFields."));
        }

        return result;
    }

    /// <summary>
    /// A row may ask for an existing product to go live. It is refused when no Active variant with a price would be there to
    /// buy once the whole file is applied; the file never activates variants it does not list.
    /// </summary>
    private static void CheckActivation(
        List<CatalogImportPlanRow<ParsedProductRow>> products,
        IReadOnlyList<CatalogImportPlanRow<ParsedVariantRow>> variants,
        IReadOnlyList<ExistingVariant> existingVariants,
        Func<string?, string?> productKey,
        Func<Guid, decimal> basePrice)
    {
        var asked = products
            .Select((row, position) => (row, position))
            .Where(x => x.row.ExistingId is not null && x.row.Status != CatalogImportRowStatus.New && x.row.Changes?.Any(c => c.Field == "Status" && Fold(c.After) == "ACTIVE") == true)
            .ToList();
        if (asked.Count == 0)
        {
            return;
        }

        var planned = variants.Where(v => v.Status is not (CatalogImportRowStatus.Invalid or CatalogImportRowStatus.Skip)).ToList();
        var inFile = planned.Where(v => v.ExistingId is not null && v.Status != CatalogImportRowStatus.New).ToDictionary(v => v.ExistingId!.Value);
        var sellable = new Dictionary<string, bool>();
        foreach (var variant in existingVariants)
        {
            var change = inFile.GetValueOrDefault(variant.Id)?.Row;
            Add(change is null ? variant.ProductId.ToString() : productKey(change.ProductImportKey)!, change?.Status ?? variant.Status.ToString(), change?.PriceOverride ?? variant.PriceOverride);
        }

        foreach (var row in planned.Where(v => v.Status == CatalogImportRowStatus.New).Select(v => v.Row))
        {
            Add(productKey(row.ProductImportKey)!, row.Status, row.PriceOverride);
        }

        foreach (var (row, position) in asked)
        {
            var id = row.ExistingId!.Value.ToString();
            // sellable: missing = no Active variant; false = Active ones rely on the product's own price
            if (!sellable.TryGetValue(id, out var priced) || (!priced && PriceAfter(row) <= 0))
            {
                products[position] = row with
                {
                    Status = CatalogImportRowStatus.Invalid,
                    Errors = [Say("The product can't be made Active: it needs at least one Active variant with a price above zero. Add its variant rows with Status Active, or set their prices first.", "لا يمكن تفعيل المنتج: يحتاج خيارًا واحدًا على الأقل بحالة Active وسعر أكبر من صفر. أضف صفوف خياراته بحالة Active، أو حدد أسعارها أولًا.")],
                };
            }
        }

        return;

        void Add(string product, string? status, decimal? price)
        {
            if (Fold(status) == "ACTIVE")
            {
                sellable[product] = sellable.GetValueOrDefault(product) || price > 0;
            }
        }

        decimal PriceAfter(CatalogImportPlanRow<ParsedProductRow> row) => row.Row.Price ?? basePrice(row.ExistingId!.Value);
    }

    // ---------- small rules ----------

    private static string? StatusProblem(ProductStatus from, ProductStatus to) => (from, to) switch
    {
        _ when from == to => null,
        (ProductStatus.Archived, not ProductStatus.Draft) => Say($"An archived product must go back to Draft before it can be {to}.", $"يجب أن يعود المنتج المؤرشف إلى Draft قبل أن يصبح {to}."),
        (not ProductStatus.Archived, ProductStatus.Draft) => Say($"An {from} product can't go back to Draft. Use Inactive or Archived.", $"لا يمكن أن يعود منتج بحالة {from} إلى Draft. استخدم Inactive أو Archived."),
        (ProductStatus.Draft, ProductStatus.Inactive) => Say("A Draft product is already hidden: it can become Active or Archived, not Inactive.", "المنتج بحالة Draft مخفي بالفعل: يمكن أن يصبح Active أو Archived، وليس Inactive."),
        _ => null,
    };

    private static string? VariantStatusProblem(ProductVariantStatus from, ProductVariantStatus to, decimal? price) => (from, to) switch
    {
        _ when from == to => null,
        (_, ProductVariantStatus.Draft) => Say($"An {from} variant can't go back to Draft. Use Inactive or Archived.", $"لا يمكن أن يعود خيار بحالة {from} إلى Draft. استخدم Inactive أو Archived."),
        (ProductVariantStatus.Archived, ProductVariantStatus.Inactive) => Say("An archived variant must be made Active before it can be Inactive.", "يجب أن يصبح الخيار المؤرشف Active قبل أن يصبح Inactive."),
        (_, ProductVariantStatus.Active) when price is not > 0 => Say("The variant can't be made Active without a price above zero.", "لا يمكن تفعيل الخيار بلا سعر أكبر من صفر."),
        _ => null,
    };

    /// <summary>A row for an existing variant may leave ParentSKU blank: it stays where it is.</summary>
    private static ParsedVariantRow FillParent(ParsedVariantRow row, IReadOnlyDictionary<string, ExistingVariant> variantBySku) =>
        string.IsNullOrWhiteSpace(row.ProductImportKey) && row.Sku is { Length: > 0 } sku && variantBySku.TryGetValue(sku, out var existing)
            ? row with { ProductImportKey = existing.ProductId.ToString() }
            : row;

    /// <summary>The file's option rows plus one for every choice a variant row names that has none.</summary>
    private static List<ParsedOptionRow> WithVariantOptions(IReadOnlyList<ParsedOptionRow> options, IReadOnlyList<ParsedVariantRow> variants)
    {
        var result = options.Where(o => !(o.IsDerived && string.IsNullOrWhiteSpace(o.ProductImportKey))).ToList();
        var seen = result.Select(o => (Fold(o.ProductImportKey), Fold(o.GroupKey), Fold(o.Value))).ToHashSet();
        foreach (var variant in variants.Where(v => !string.IsNullOrWhiteSpace(v.ProductImportKey)))
        {
            foreach (var pair in variant.SelectedOptionPairs ?? [])
            {
                if (seen.Add((Fold(variant.ProductImportKey), Fold(pair.Key), Fold(pair.Value))))
                {
                    result.Add(new ParsedOptionRow(variant.ProductImportKey, pair.Key, pair.Value, pair.Value, result.Count, variant.RowNumber, null, true));
                }
            }
        }

        return result;
    }

    private static List<(string Group, string Value)> PickedOptions(
        ParsedVariantRow row, string? target, IReadOnlySet<(string, string, string)> validPairs, List<string> errors, List<CatalogImportFieldIssue> issues)
    {
        var picked = new List<(string Group, string Value)>();
        if (row.SelectedOptionPairs is { Count: > 0 } pairs)
        {
            foreach (var pair in pairs)
            {
                var choice = (Fold(pair.Key), Fold(pair.Value));
                if (target is not null && !validPairs.Contains((target, choice.Item1, choice.Item2)))
                {
                    errors.Add(Say($"Variant option '{pair.Key}={pair.Value}' was not found.", $"القيمة «{pair.Key}={pair.Value}» غير موجودة."));
                    issues.Add(new("SelectedOptionPairs", $"{pair.Key}={pair.Value}", "UnknownVariantOption"));
                }
                else if (picked.Any(p => p.Group == choice.Item1 && p != choice))
                {
                    errors.Add(Say($"VariantOptions gives '{pair.Key}' more than one value.", $"عمود VariantOptions يعطي «{pair.Key}» أكثر من قيمة."));
                }

                picked.Add(choice);
            }

            return picked.Distinct().ToList();
        }

        // The older layout lists bare values: each must belong to exactly one group of the product.
        foreach (var value in row.SelectedOptionValues)
        {
            var groups = target is null ? [] : validPairs.Where(p => p.Item1 == target && p.Item3 == Fold(value)).Take(2).ToList();
            if (groups.Count == 1)
            {
                picked.Add((groups[0].Item2, groups[0].Item3));
                continue;
            }

            if (target is not null)
            {
                errors.Add(groups.Count == 0
                    ? Say($"Variant option '{value}' was not found.", $"القيمة «{value}» غير موجودة.")
                    : Say($"Variant option '{value}' is in more than one group. Use SelectedOptionPairs (Group=Value).", $"القيمة «{value}» موجودة في أكثر من مجموعة. استخدم SelectedOptionPairs (Group=Value)."));
                issues.Add(new("SelectedOptionValues", value, "UnknownVariantOption"));
            }
        }

        return picked.Distinct().ToList();
    }

    public static (string Group, string Value)? ParsePair(string? text)
    {
        var parts = (text ?? string.Empty).Split('=', 2, StringSplitOptions.TrimEntries);
        return parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0 ? (parts[0], parts[1]) : null;
    }

    private static string Combination(IEnumerable<(string Group, string Value)> pairs) =>
        string.Join('|', pairs.Select(p => $"{p.Group}={p.Value}").Order(StringComparer.Ordinal));

    private static string OptionsText(IEnumerable<(string Group, string Value)> pairs) =>
        string.Join("; ", pairs.Select(p => $"{p.Group}={p.Value}".ToLowerInvariant()).Order(StringComparer.Ordinal));

    /// <summary>
    /// The client's sheet has no order column for option groups: their order is the one <c>VariantGroups</c> lists them in. The groups
    /// it names trade places among themselves, so a list that leaves some out moves none of those, and an order that already agrees changes nothing.
    /// </summary>
    private static void OrderAsListed(
        List<CatalogImportPlanRow<ParsedOptionGroupRow>> plan, Dictionary<Guid, ExistingGroup> groups, Func<string?, string?> productKey)
    {
        var listed = plan
            .Select((Row, Index) => (Row, Index))
            .Where(x => x.Row.Status is CatalogImportRowStatus.Updated or CatalogImportRowStatus.Duplicate
                && (x.Row.Row.IsDerived || x.Row.Row.SortOrder is null)
                && x.Row.ExistingId is { } id && groups.TryGetValue(id, out var group) && group.ParentOptionId is null)
            .Select(x => (x.Row, x.Index, Group: groups[x.Row.ExistingId!.Value]))
            .GroupBy(x => productKey(x.Row.Row.ProductImportKey));
        foreach (var product in listed.Select(p => p.ToList()))
        {
            if (product.Zip(product.Skip(1)).All(pair => pair.First.Group.SortOrder <= pair.Second.Group.SortOrder))
            {
                continue;
            }

            var next = int.MinValue;
            foreach (var (item, place) in product.Zip(product.Select(x => x.Group.SortOrder).Order()))
            {
                next = next == int.MinValue ? place : Math.Max(next + 1, place);
                if (item.Group.SortOrder == next)
                {
                    continue;
                }

                var row = item.Row.Row;
                var changes = (item.Row.Changes ?? []).ToList();
                Changed(changes, "SortOrder", item.Group.SortOrder.ToString(), next.ToString());
                plan[item.Index] = item.Row with
                {
                    // A name typed in VariantGroups only points at the group; it is not a new name for it.
                    Row = row.IsDerived
                        ? row with { DisplayName = item.Group.DisplayName, DisplayNameAr = item.Group.DisplayNameAr, IsRequired = item.Group.IsRequired, SortOrder = next }
                        : row with { SortOrder = next },
                    Status = CatalogImportRowStatus.Updated,
                    Changes = changes,
                };
            }
        }
    }

    private static CatalogImportRowStatus StatusOf(bool exists, IReadOnlyCollection<CatalogImportChange> changes) =>
        !exists ? CatalogImportRowStatus.New : changes.Count > 0 ? CatalogImportRowStatus.Updated : CatalogImportRowStatus.Duplicate;

    /// <summary>A blank sheet value means "leave it", so it is never a change.</summary>
    private static void Changed(List<CatalogImportChange> changes, string field, string? before, string? after, bool ignoreCase = false)
    {
        if (string.IsNullOrWhiteSpace(after)
            || CatalogImportText.Same(before, after)
            || (ignoreCase && string.Equals(before, after.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        changes.Add(new(field, before, after));
    }

    private static void ListChanged(
        List<CatalogImportChange> changes, string field, IEnumerable<string> before, IReadOnlyList<string> after, bool given, bool clear)
    {
        var old = before.Order(StringComparer.OrdinalIgnoreCase).ToList();
        var wanted = given ? after : [];
        if ((given || clear) && !old.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(wanted))
        {
            changes.Add(new(field, string.Join("; ", old), string.Join("; ", wanted)));
        }
    }

    private static void TooLong(List<string> errors, string field, string? value, int max)
    {
        if (value?.Trim().Length > max)
        {
            errors.Add(Say($"{field} must be {max:N0} characters or fewer.", $"يجب ألا يزيد {field} على {max:N0} حرف."));
        }
    }

    private static void InvalidOperation(List<string> errors, string? text)
    {
        if (text is not null)
        {
            errors.Add(Say($"Operation '{text}' is not one of {string.Join(", ", Enum.GetNames<CatalogImportOperation>())}.", $"العملية «{text}» غير معروفة. المتاح: {string.Join(", ", Enum.GetNames<CatalogImportOperation>())}."));
        }
    }

    private static void UnknownClearFields(List<string> errors, IReadOnlyList<string>? fields, string[] known)
    {
        foreach (var field in (fields ?? []).Where(f => !known.Contains(f.Trim(), StringComparer.OrdinalIgnoreCase)))
        {
            errors.Add(Say($"ClearFields: '{field}' can't be cleared here. Use {string.Join(", ", known)}.", $"عمود ClearFields: لا يمكن مسح «{field}» هنا. المتاح: {string.Join(", ", known)}."));
        }
    }

    private static void ModeProblem(List<string> errors, CatalogImportMode mode, bool exists, string what)
    {
        if (mode == CatalogImportMode.UpdateOnly && !exists)
        {
            errors.Add(Say($"{what} does not exist, and this import only updates existing records.", $"{what}: غير موجود، وهذا الاستيراد يحدّث الموجود فقط."));
        }
        else if (mode == CatalogImportMode.CreateOnly && exists)
        {
            errors.Add(Say($"{what} already exists, and this import only creates new records.", $"{what}: موجود بالفعل، وهذا الاستيراد ينشئ الجديد فقط."));
        }
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
