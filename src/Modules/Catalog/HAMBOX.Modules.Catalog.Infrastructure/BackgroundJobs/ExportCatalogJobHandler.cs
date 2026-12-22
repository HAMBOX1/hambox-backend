using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using HAMBOX.Application.Abstractions;
using HAMBOX.Application.BackgroundJobs;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.ImportExport;
using HAMBOX.Modules.Catalog.Application.Services;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Collections;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Packaging;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Catalog.Infrastructure.Packaging;
using HAMBOX.Modules.Suppliers.Application.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Infrastructure.BackgroundJobs;

internal sealed class ExportCatalogJobHandler(
    IBackgroundJobSerializer serializer,
    ICatalogDbContext catalogDb,
    ISuppliersDbContext suppliersDb,
    IFileStorage fileStorage,
    IHamboxPackageWriter packageWriter,
    IPackageCryptoService crypto,
    ICatalogPackageSecretProtector secretProtector)
    : BackgroundJobHandlerBase<ExportCatalogJobPayload>(serializer)
{
    public override string JobType => CatalogJobTypes.ExportPackage;

    public override async Task HandleAsync(
        ExportCatalogJobPayload payload, IBackgroundJobContext context, CancellationToken cancellationToken)
    {
        var job = await catalogDb.CatalogPackageJobs.FirstOrDefaultAsync(j => j.Id == payload.PackageJobId, cancellationToken)
            ?? throw new InvalidOperationException($"CatalogPackageJob '{payload.PackageJobId}' was not found.");

        try
        {
            var packagePassword = string.IsNullOrEmpty(payload.PackagePassword)
                ? payload.PackagePassword
                : secretProtector.Unprotect(payload.PackagePassword);

            if (payload.EntityType is CatalogImportEntityType.Categories or CatalogImportEntityType.Collections)
            {
                var (rows, sheet) = await BuildSheetAsync(payload, cancellationToken);
                await SaveFileAsync(
                    job, context, ClientSheetsWriter.Sheet(payload.EntityType, sheet), $"{SheetFileName(payload.EntityType)}-{DateTime.UtcNow:yyyyMMddHHmmss}.xlsx",
                    XlsxContentType, rows, cancellationToken);
                return;
            }

            if (payload.EntityType == CatalogImportEntityType.FilterLists)
            {
                var filters = await CatalogFilter.LoadAsync(catalogDb, cancellationToken);
                var rows = await FilterListRowsAsync(payload.RecordIds?.ToHashSet(), filters, cancellationToken);
                await SaveFileAsync(
                    job, context, ClientSheetsWriter.FilterLists(rows, filters), $"filter-lists-{DateTime.UtcNow:yyyyMMddHHmmss}.xlsx", XlsxContentType, rows.Count, cancellationToken);
                return;
            }

            if (payload.EntityType == CatalogImportEntityType.Pricing)
            {
                var prices = await BuildPackageAsync(payload with
                {
                    Options = payload.Options with
                    {
                        IncludeVariants = true, IncludeCategories = false, IncludeCollections = false, IncludeImages = false, IncludeDigitalCodes = false,
                    },
                }, cancellationToken);
                await SaveFileAsync(
                    job, context, ClientSheetsWriter.Sheet(payload.EntityType, prices), $"pricing-{DateTime.UtcNow:yyyyMMddHHmmss}.xlsx",
                    XlsxContentType, prices.Prices?.Count ?? 0, cancellationToken);
                return;
            }

            var package = await BuildPackageAsync(payload, cancellationToken);
            await ReportProgress(job, context, 40, cancellationToken);

            string fileName;
            string contentType;
            byte[] fileBytes;

            switch (payload.Format)
            {
                case CatalogPackageFormat.Hambox:
                    await using (var stream = await packageWriter.WriteAsync(
                        package, payload.EncryptCodes, packagePassword, cancellationToken))
                    {
                        using var buffer = new MemoryStream();
                        await stream.CopyToAsync(buffer, cancellationToken);
                        fileBytes = buffer.ToArray();
                    }

                    if (payload.PasswordProtectPackage)
                    {
                        var encrypted = crypto.Encrypt(fileBytes, packagePassword!);
                        fileBytes = [.. PackageMagic.WholePackage, .. encrypted];
                    }

                    fileName = $"catalog-export-{DateTime.UtcNow:yyyyMMddHHmmss}.hambox";
                    contentType = "application/zip";
                    break;

                case CatalogPackageFormat.Xlsx:
                    fileBytes = BuildCatalogXlsx(package);
                    fileName = $"catalog-export-{DateTime.UtcNow:yyyyMMddHHmmss}.xlsx";
                    contentType = XlsxContentType;
                    break;

                default:
                    fileBytes = BuildProductsCsv(package.Products);
                    fileName = $"catalog-export-{DateTime.UtcNow:yyyyMMddHHmmss}.csv";
                    contentType = "text/csv";
                    break;
            }

            await SaveFileAsync(job, context, fileBytes, fileName, contentType, package.Products.Count, cancellationToken);
        }
        catch (Exception ex)
        {
            job.MarkFailed(ex.Message);
            await catalogDb.SaveChangesAsync(cancellationToken);
            throw;
        }
    }

    private const string XlsxContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private static string SheetFileName(CatalogImportEntityType entityType) =>
        entityType == CatalogImportEntityType.Collections ? "internal-categories" : "categories";

    private async Task SaveFileAsync(
        CatalogPackageJob job, IBackgroundJobContext context, byte[] fileBytes, string fileName, string contentType, int rows, CancellationToken cancellationToken)
    {
        await ReportProgress(job, context, 80, cancellationToken);

        using var saveStream = new MemoryStream(fileBytes);
        var stored = await fileStorage.SaveAsync(saveStream, fileName, contentType, "catalog-exports", cancellationToken);

        var summary = new CatalogPackageSummary(rows, 0, 0, 0, []);
        job.MarkCompleted(stored.StorageKey, stored.FileName, JsonSerializer.Serialize(summary));
        await catalogDb.SaveChangesAsync(cancellationToken);
        await context.ReportProgressAsync(100, cancellationToken);
    }

    /// <summary>The storefront categories or the internal ones, products or not: all of them, or the ones asked for.</summary>
    private async Task<(int Rows, ParsedCatalogPackage Package)> BuildSheetAsync(ExportCatalogJobPayload payload, CancellationToken ct)
    {
        var wanted = payload.RecordIds?.ToHashSet();
        if (payload.EntityType == CatalogImportEntityType.Collections)
        {
            var all = await catalogDb.ProductCollections.AsNoTracking().ToListAsync(ct);
            var ordered = InTreeOrder(all, c => c.Id, c => c.ParentId, c => (c.SortOrder, c.Name)).Where(c => wanted?.Contains(c.Id) ?? true).ToList();
            return (ordered.Count, ParsedCatalogPackage.Empty with { Collections = CollectionRows(all, ordered) });
        }

        var categories = await catalogDb.Categories.AsNoTracking().ToListAsync(ct);
        var rows = InTreeOrder(categories, c => c.Id, c => c.ParentId, c => (c.SortOrder, c.NameEn)).Where(c => wanted?.Contains(c.Id) ?? true).ToList();
        return (rows.Count, ParsedCatalogPackage.Empty with { Categories = await CategoryRowsAsync(categories, rows, ct) });
    }

    /// <summary>The store default first, then the categories in tree order: a row per filter, or one row saying whose list the category follows.</summary>
    private async Task<List<string[]>> FilterListRowsAsync(HashSet<Guid>? wanted, IReadOnlyList<CatalogFilter> filters, CancellationToken ct)
    {
        var categories = await catalogDb.Categories.AsNoTracking().ToListAsync(ct);
        var byId = categories.ToDictionary(c => c.Id);
        var lists = new CategoryFilterLists(await catalogDb.CategoryFacetSettings.AsNoTracking().ToListAsync(ct), id => byId.GetValueOrDefault(id)?.ParentId);
        var names = filters.ToDictionary(f => f.Key, f => f.Name, StringComparer.OrdinalIgnoreCase);
        string Slug(Guid id) => id == CategoryFacetSetting.DefaultCategoryId ? ParsedFilterListRow.DefaultSlug : byId[id].Slug;

        var rows = new List<string[]>();
        var ordered = InTreeOrder(categories, c => c.Id, c => c.ParentId, c => (c.SortOrder, c.NameEn)).Select(c => (c.Id, Name: c.NameEn));
        foreach (var (id, name) in ordered.Prepend((CategoryFacetSetting.DefaultCategoryId, "Default list")).Where(c => wanted?.Contains(c.Item1) ?? true))
        {
            if (lists.Own(id) is not { } own)
            {
                var state = lists.SourceFor(id) is { } source ? $"Inherited from {Slug(source)}" : "Not set: every filter is shown";
                rows.Add([Slug(id), name, state, "", "", "", "", "", "", "", "", "", "", ""]);
                continue;
            }

            rows.AddRange(own.Select((f, i) => new[]
            {
                Slug(id), name, "Own", f.GroupKey, names.GetValueOrDefault(f.GroupKey, "(no longer exists)"), (i + 1).ToString(), f.IsVisible ? "yes" : "no",
                f.DisplayNameEn ?? "", f.DisplayNameAr ?? "", f.DependsOnGroupKey ?? "", string.Join("|", f.DependsOnValues ?? []), f.IsSearchable ? "yes" : "no", "", "",
            }));
        }

        return rows;
    }

    /// <summary>Each record followed by the ones under it, siblings by position: the order the admin page shows them in.</summary>
    private static List<T> InTreeOrder<T>(IReadOnlyList<T> all, Func<T, Guid> id, Func<T, Guid?> parentId, Func<T, (int, string)> order)
        where T : class
    {
        var ids = all.Select(id).ToHashSet();
        var children = all.OrderBy(order).ToLookup(x => parentId(x) is { } parent && ids.Contains(parent) ? parent : Guid.Empty);
        var result = new List<T>();
        var seen = new HashSet<Guid>();
        void Add(Guid parent)
        {
            foreach (var item in children[parent].Where(x => seen.Add(id(x))))
            {
                result.Add(item);
                Add(id(item));
            }
        }

        Add(Guid.Empty);
        result.AddRange(all.Where(x => !seen.Contains(id(x)))); // a loop already in the data must not hide its categories
        return result;
    }

    private async Task<List<ParsedCategoryRow>> CategoryRowsAsync(List<Category> all, IReadOnlyList<Category> rows, CancellationToken ct)
    {
        var byId = all.ToDictionary(c => c.Id);
        var filters = new CategoryFilterLists(
            await catalogDb.CategoryFacetSettings.AsNoTracking().ToListAsync(ct), id => byId.GetValueOrDefault(id)?.ParentId);
        return rows.Select((c, i) =>
        {
            var (added, dropped) = filters.Difference(c.Id, c.ParentId);
            return new ParsedCategoryRow(
                i + 1, c.Slug, c.NameEn, c.NameAr, c.ParentId.HasValue ? byId.GetValueOrDefault(c.ParentId.Value)?.Slug : null,
                c.IsActive, c.SortOrder,
                c.IsDraft ? "Draft" : c.IsActive ? "Active" : "Inactive",
                c.DescriptionHtml, c.DescriptionAr, added, dropped);
        }).ToList();
    }

    private static List<ParsedCollectionRow> CollectionRows(List<ProductCollection> all, IReadOnlyList<ProductCollection> rows)
    {
        var index = IndexOf(all);
        return rows.Select((c, i) => new ParsedCollectionRow(
            i + 1, c.Name, c.Description, c.Color, c.Icon,
            index.Parent(c.Id) is { } parent ? index.Ref(parent) : null, c.SortOrder,
            index.Key(c.Id), index.Parent(c.Id) is { } parentId ? index.Key(parentId) : null)).ToList();
    }

    private static InternalCategoryIndex IndexOf(IEnumerable<ProductCollection> all) => new(all.Select(c => (c.Id, c.Name, c.ParentId)));

    private static async Task ReportProgress(CatalogPackageJob job, IBackgroundJobContext context, int percent, CancellationToken ct)
    {
        job.ReportProgress(percent);
        await context.ReportProgressAsync(percent, ct);
    }

    private async Task<ParsedCatalogPackage> BuildPackageAsync(ExportCatalogJobPayload payload, CancellationToken ct)
    {
        var productIds = payload.ProductIds.ToHashSet();
        var options = payload.Options;

        var products = await catalogDb.Products.AsNoTracking()
            .Where(p => productIds.Contains(p.Id))
            .Include(p => p.Images)
            .Include(p => p.AdditionalCategories)
            .Include(p => p.Collections)
            .ToListAsync(ct);

        var variants = options.IncludeVariants
            ? await catalogDb.ProductVariants.AsNoTracking().AsSplitQuery()
                .Where(v => productIds.Contains(v.ProductId))
                .Include(v => v.SelectedOptions).Include(v => v.Categories).Include(v => v.Collections)
                .ToListAsync(ct)
            : [];

        var referencedCategoryIds = products.Select(p => p.CategoryId)
            .Concat(variants.Where(v => v.CategoryId is not null).Select(v => v.CategoryId!.Value))
            .Concat(variants.SelectMany(v => v.Categories.Select(c => c.CategoryId)))
            .Concat(products.SelectMany(p => p.AdditionalCategories.Select(ac => ac.CategoryId)))
            .ToHashSet();

        var allCategories = options.IncludeCategories
            ? await catalogDb.Categories.AsNoTracking().ToListAsync(ct)
            : [];
        var categoriesInScope = CollectWithAncestors(allCategories, referencedCategoryIds);
        var categorySlugById = allCategories.ToDictionary(c => c.Id, c => c.Slug);

        var categoryRows = await CategoryRowsAsync(allCategories, categoriesInScope, ct);

        var referencedCollectionIds = products.SelectMany(p => p.Collections.Select(pc => pc.CollectionId))
            .Concat(variants.SelectMany(v => v.Collections.Select(c => c.CollectionId))).ToHashSet();

        var allCollections = options.IncludeCollections
            ? await catalogDb.ProductCollections.AsNoTracking().ToListAsync(ct)
            : [];
        var collectionsInScope = CollectCollectionsWithAncestors(allCollections, referencedCollectionIds);
        var collectionIndex = IndexOf(allCollections);
        var collectionNameById = allCollections.ToDictionary(c => c.Id, c => collectionIndex.Ref(c.Id));

        var collectionRows = CollectionRows(allCollections, collectionsInScope);

        var images = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        // A product without a SKU of its own is written with its short code, which the import understands, unless two products share it.
        var shortCodes = new CatalogProductLookup(
            (await catalogDb.Products.AsNoTracking().Select(p => new { p.Id, p.ParentSku }).ToListAsync(ct)).Select(p => (p.Id, p.ParentSku)));
        string Code(Guid id) => shortCodes.Find(CatalogProductLookup.ShortCode(id)) == id ? CatalogProductLookup.ShortCode(id) : id.ToString();
        var productIdToParentKey = products.ToDictionary(p => p.Id, p => p.ParentSku ?? Code(p.Id));
        var productRows = new List<ParsedProductRow>();
        var index = 0;
        foreach (var product in products)
        {
            index++;
            var imagePaths = new List<string>();
            if (options.IncludeImages)
            {
                foreach (var image in product.Images.OrderBy(i => i.DisplayOrder))
                {
                    var extension = Path.GetExtension(image.FileName);
                    var relativePath = $"products/{product.Id}/{image.Id}{extension}";
                    try
                    {
                        await using var imgStream = await fileStorage.OpenReadAsync(image.StorageKey, ct);
                        using var buffer = new MemoryStream();
                        await imgStream.CopyToAsync(buffer, ct);
                        images[relativePath] = buffer.ToArray();
                        imagePaths.Add(relativePath);
                    }
                    catch (FileNotFoundException)
                    {
                        // Image file missing from disk — skip it rather than fail the whole export.
                    }
                }
            }

            productRows.Add(new ParsedProductRow(
                index,
                productIdToParentKey[product.Id],
                product.NameEn,
                options.IncludeLocalization ? product.NameAr : null,
                product.DescriptionEn,
                options.IncludeLocalization ? product.DescriptionAr : null,
                product.Price,
                categorySlugById.GetValueOrDefault(product.CategoryId, string.Empty),
                product.Status.ToString(),
                options.IncludeInventory ? product.StockQuantity : 0,
                imagePaths,
                product.AdditionalCategories.Select(ac => categorySlugById.GetValueOrDefault(ac.CategoryId, string.Empty))
                    .Where(s => s.Length > 0).ToList(),
                product.Collections.Select(pc => collectionNameById.GetValueOrDefault(pc.CollectionId, string.Empty))
                    .Where(s => s.Length > 0).ToList(),
                product.AdditionalDescriptionEn,
                options.IncludeLocalization ? product.AdditionalDescriptionAr : null,
                null,
                productIdToParentKey[product.Id],
                product.SortOrder,
                CatalogImportOperation.Auto,
                product.IsParentProduct,
                Limits: Limits(product.MaxQuantityPerOrder, product.MaxQuantityPerUserPerDay, product.RequiresManualReview, product.ExemptMembersFromPurchaseLimits)));
        }

        static ParsedLimits Limits(int? perOrder, int? perDay, bool review, bool exempt) => new(perOrder ?? 0, perDay ?? 0, review, exempt);

        // What a variant says itself; a list whose names were left out of this export stays blank, never "none".
        IReadOnlyList<string>? Names(bool own, IEnumerable<Guid> ids, IReadOnlyDictionary<Guid, string> names)
        {
            var all = ids.ToList();
            return own && all.All(names.ContainsKey) ? all.Select(id => names[id]).ToList() : null;
        }

        ParsedVariantContent? Content(ProductVariant v) => ParsedVariantContent.OwnFieldsOf(v) is not { Count: > 0 } fields ? null : new(
            v.NameEn, options.IncludeLocalization ? v.NameAr : null, v.DescriptionEn, options.IncludeLocalization ? v.DescriptionAr : null,
            options.IncludeLocalization ? v.AdditionalDescriptionAr : null,
            v.CategoryId is { } own ? categorySlugById.GetValueOrDefault(own) : null,
            Names(v.HasOwnCategories, v.Categories.Select(c => c.CategoryId), categorySlugById),
            Names(v.HasOwnCollections, v.Collections.Select(c => c.CollectionId), collectionNameById),
            v.ImageUrl, fields);

        var optionGroupRows = new List<ParsedOptionGroupRow>();
        var optionRows = new List<ParsedOptionRow>();
        var variantRows = new List<ParsedVariantRow>();
        var codeRows = new List<ParsedCodeRow>();
        var priceRows = new List<ParsedPriceRow>();

        if (options.IncludeVariants)
        {
            var optionGroups = await catalogDb.ProductOptionGroups.AsNoTracking()
                .Where(g => productIds.Contains(g.ProductId))
                .Include(g => g.Options)
                .ToListAsync(ct);
            var optionGroupById = optionGroups.ToDictionary(g => g.Id);
            var optionById = optionGroups.SelectMany(g => g.Options).ToDictionary(o => o.Id);
            foreach (var group in optionGroups)
            {
                var parentKey = group.ParentOptionId.HasValue && optionById.TryGetValue(group.ParentOptionId.Value, out var parentOption)
                    && optionGroupById.TryGetValue(parentOption.OptionGroupId, out var parentGroup)
                    ? $"{parentGroup.Key}={parentOption.Value}"
                    : null;
                optionGroupRows.Add(new ParsedOptionGroupRow(
                    productIdToParentKey[group.ProductId], group.Key, group.DisplayName, parentKey, group.SortOrder, group.IsRequired,
                    optionGroupRows.Count + 1, options.IncludeLocalization ? group.DisplayNameAr : null, parentKey is not null));

                foreach (var option in group.Options)
                {
                    optionRows.Add(new ParsedOptionRow(productIdToParentKey[group.ProductId], group.Key, option.Value, option.Label, option.SortOrder, optionRows.Count + 1, options.IncludeLocalization ? option.LabelAr : null));
                }
            }

            var vIndex = 0;
            var productById = products.ToDictionary(p => p.Id);
            foreach (var variant in variants.OrderBy(v => productById[v.ProductId].NameEn, StringComparer.OrdinalIgnoreCase).ThenBy(v => v.ProductId).ThenBy(v => v.SortOrder).ThenBy(v => v.Sku))
            {
                vIndex++;
                var selectedValues = variant.SelectedOptions
                    .Select(so => optionById.GetValueOrDefault(so.OptionId)?.Value)
                    .Where(v => v is not null)
                    .Select(v => v!)
                    .ToList();

                var selectedPairs = variant.SelectedOptions
                    .Select(so => optionById.GetValueOrDefault(so.OptionId))
                    .Where(o => o is not null)
                    .Select(o => new KeyValuePair<string, string>(optionGroupById.GetValueOrDefault(o!.OptionGroupId)?.Key ?? string.Empty, o!.Value))
                    .Where(p => p.Key.Length > 0)
                    .Distinct()
                    .ToList();

                variantRows.Add(new ParsedVariantRow(
                    vIndex, variant.Sku, productIdToParentKey.GetValueOrDefault(variant.ProductId, string.Empty),
                    variant.PriceOverride, variant.ComparePrice, variant.Status.ToString(), variant.LowStockThreshold,
                    variant.MembershipPlanId, selectedValues, variant.DescriptionHtml,
                    CatalogImportOperation.Auto, false, variant.SortOrder, selectedPairs, null, null, Content(variant),
                    variant.HasOwnLimits ? Limits(variant.MaxQuantityPerOrder, variant.MaxQuantityPerUserPerDay, variant.RequiresManualReview, variant.ExemptMembersFromPurchaseLimits) : null));
                var priced = productById[variant.ProductId];
                var picked = selectedPairs.Select(p => p.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                priceRows.Add(new ParsedPriceRow(
                    vIndex, variant.Sku, "USD",
                    // What a variant costs is staff-only data: it travels only with the supplier/cost option, which needs ViewCosts.
                    options.IncludeSuppliers ? variant.CostPrice : null,
                    // A variant without a price of its own sells at the product's; the import knows that price is not a change.
                    variant.PriceOverride ?? (priced.Price > 0 ? priced.Price : null), variant.SalePrice, variant.MemberPrice, variant.SaleStartsOn, variant.SaleEndsOn,
                    ProductName: variant.NameEn ?? (picked.Count == 0 ? priced.NameEn : $"{priced.NameEn} - {string.Join(" - ", picked)}"),
                    CompareAtPrice: variant.ComparePrice));
            }

            if (options.IncludeDigitalCodes)
            {
                var variantIds = variants.Select(v => v.Id).ToHashSet();
                var variantSkuById = variants.ToDictionary(v => v.Id, v => v.Sku);
                var batches = await catalogDb.InventoryBatches.AsNoTracking()
                    .Where(b => variantIds.Contains(b.VariantId)).ToDictionaryAsync(b => b.Id, ct);

                var codes = await catalogDb.DigitalInventoryCodes.AsNoTracking()
                    .Where(c => variantIds.Contains(c.VariantId))
                    .ToListAsync(ct);

                var cIndex = 0;
                foreach (var code in codes)
                {
                    cIndex++;
                    codeRows.Add(new ParsedCodeRow(
                        cIndex,
                        variantSkuById.GetValueOrDefault(code.VariantId, string.Empty),
                        code.DigitalCode,
                        code.SerialNumber,
                        code.Pin,
                        code.PurchaseCost,
                        code.Currency,
                        code.ExpirationDate,
                        batches.GetValueOrDefault(code.BatchId)?.Name,
                        code.Notes));
                }
            }
        }

        var supplierMappingRows = new List<ParsedSupplierMappingRow>();
        if (options.IncludeSuppliers)
        {
            var mappings = await suppliersDb.SupplierProductMappings.AsNoTracking()
                .Where(m => productIds.Contains(m.InternalProductId))
                .ToListAsync(ct);
            var supplierIds = mappings.Select(m => m.SupplierId).ToHashSet();
            var supplierCodeById = await suppliersDb.Suppliers.AsNoTracking()
                .Where(s => supplierIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, s => s.Code, ct);
            var productKeyById = productIdToParentKey;

            foreach (var mapping in mappings)
            {
                if (!productKeyById.TryGetValue(mapping.InternalProductId, out var productKey)
                    || !supplierCodeById.TryGetValue(mapping.SupplierId, out var supplierCode))
                {
                    continue;
                }

                supplierMappingRows.Add(new ParsedSupplierMappingRow(
                    productKey, supplierCode, mapping.ExternalProductId, mapping.ExternalSku, mapping.BuyingPrice, mapping.Currency, mapping.Priority));
            }
        }

        return new ParsedCatalogPackage(
            categoryRows, productRows, optionGroupRows, optionRows, variantRows, codeRows, supplierMappingRows, images, payload.EncryptCodes,
            collectionRows, priceRows);
    }

    private static List<Category> CollectWithAncestors(List<Category> allCategories, HashSet<Guid> seedIds)
    {
        var byId = allCategories.ToDictionary(c => c.Id);
        var result = new Dictionary<Guid, Category>();

        foreach (var id in seedIds)
        {
            var current = byId.GetValueOrDefault(id);
            while (current is not null && result.TryAdd(current.Id, current))
            {
                current = current.ParentId.HasValue ? byId.GetValueOrDefault(current.ParentId.Value) : null;
            }
        }

        return [.. result.Values];
    }

    private static List<ProductCollection> CollectCollectionsWithAncestors(List<ProductCollection> allCollections, HashSet<Guid> seedIds)
    {
        var byId = allCollections.ToDictionary(c => c.Id);
        var result = new Dictionary<Guid, ProductCollection>();

        foreach (var id in seedIds)
        {
            var current = byId.GetValueOrDefault(id);
            while (current is not null && result.TryAdd(current.Id, current))
            {
                current = current.ParentId.HasValue ? byId.GetValueOrDefault(current.ParentId.Value) : null;
            }
        }

        return [.. result.Values];
    }

    private static readonly string[] ProductHeaders =
        ["ImportKey", "NameEn", "NameAr", "DescriptionEn", "DescriptionAr", "Price", "CategorySlug", "Status", "StockQuantity", "AdditionalCategorySlugs", "CollectionNames"];

    private static void WriteProductsSheet(IXLWorksheet sheet, IReadOnlyList<ParsedProductRow> products)
    {
        for (var i = 0; i < ProductHeaders.Length; i++)
        {
            sheet.Cell(1, i + 1).Value = ProductHeaders[i];
            sheet.Cell(1, i + 1).Style.Font.Bold = true;
        }

        for (var r = 0; r < products.Count; r++)
        {
            var p = products[r];
            sheet.Cell(r + 2, 1).Value = p.ImportKey;
            sheet.Cell(r + 2, 2).Value = p.NameEn;
            sheet.Cell(r + 2, 3).Value = p.NameAr ?? string.Empty;
            sheet.Cell(r + 2, 4).Value = p.DescriptionEn ?? string.Empty;
            sheet.Cell(r + 2, 5).Value = p.DescriptionAr ?? string.Empty;
            sheet.Cell(r + 2, 6).Value = p.Price ?? 0;
            sheet.Cell(r + 2, 7).Value = p.CategorySlug;
            sheet.Cell(r + 2, 8).Value = p.Status ?? string.Empty;
            sheet.Cell(r + 2, 9).Value = p.StockQuantity;
            sheet.Cell(r + 2, 10).Value = string.Join(',', p.AdditionalCategorySlugs);
            sheet.Cell(r + 2, 11).Value = string.Join(',', p.CollectionNames ?? []);
        }

        sheet.SheetView.FreezeRows(1);
        sheet.Columns().AdjustToContents();
    }

    /// <summary>The workbook the import reads back: the client's Categories, Products, Pricing and (when codes are included) Stock sheets.</summary>
    internal static byte[] BuildCatalogXlsx(ParsedCatalogPackage package) => ClientSheetsWriter.Workbook(package);

    private static byte[] BuildProductsCsv(IReadOnlyList<ParsedProductRow> products)
    {
        var builder = new StringBuilder();
        builder.AppendLine("ImportKey,NameEn,NameAr,DescriptionEn,DescriptionAr,Price,CategorySlug,Status,StockQuantity,AdditionalCategorySlugs,CollectionNames");
        foreach (var p in products)
        {
            builder.AppendLine(string.Join(',',
                Escape(p.ImportKey), Escape(p.NameEn), Escape(p.NameAr ?? ""), Escape(p.DescriptionEn ?? ""),
                Escape(p.DescriptionAr ?? ""), p.Price ?? 0, Escape(p.CategorySlug), Escape(p.Status ?? ""),
                p.StockQuantity, Escape(string.Join(';', p.AdditionalCategorySlugs)), Escape(string.Join(';', p.CollectionNames ?? []))));
        }

        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    private static string Escape(string value) => CsvCell.Escape(value);
}
