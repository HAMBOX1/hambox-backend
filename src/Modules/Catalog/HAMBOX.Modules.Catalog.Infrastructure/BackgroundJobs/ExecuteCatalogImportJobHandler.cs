using System.Net;
using System.Text.Json;
using HAMBOX.Application.Abstractions;
using HAMBOX.Application.BackgroundJobs;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.ImportExport;
using HAMBOX.Modules.Catalog.Application.Features.Inventory;
using HAMBOX.Modules.Catalog.Application.Services;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Collections;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Packaging;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Catalog.Infrastructure.Persistence;
using HAMBOX.Infrastructure.Currency;
using HAMBOX.Modules.Suppliers.Application.Abstractions;
using HAMBOX.Modules.Suppliers.Domain.Suppliers;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Infrastructure.BackgroundJobs;

/// <summary>
/// Applies a validated <see cref="ParsedCatalogPackage"/> to the database inside one transaction —
/// Catalog-only writes use a plain <see cref="CatalogDbContext"/> transaction (one schema, already
/// atomic); a package that also carries supplier mappings additionally enlists Suppliers'
/// <c>SuppliersDbContext</c> via <see cref="ICatalogSuppliersTransactionService"/>. Any unhandled
/// exception rolls back everything — "never leave partial imports" is enforced here, not by best effort.
/// </summary>
internal sealed class ExecuteCatalogImportJobHandler(
    IBackgroundJobSerializer serializer,
    CatalogDbContext catalogDb,
    ISuppliersDbContext suppliersDb,
    ICatalogSuppliersTransactionService suppliersTransaction,
    IFileStorage fileStorage,
    ICatalogImportParser parser,
    ICatalogPackageSecretProtector secretProtector,
    CurrencyExchangeRateService exchangeRates)
    : BackgroundJobHandlerBase<ExecuteCatalogImportJobPayload>(serializer)
{
    public override string JobType => CatalogJobTypes.ImportPackage;

    public override async Task HandleAsync(
        ExecuteCatalogImportJobPayload payload, IBackgroundJobContext context, CancellationToken cancellationToken)
    {
        var job = await catalogDb.CatalogPackageJobs.FirstOrDefaultAsync(j => j.Id == payload.PackageJobId, cancellationToken)
            ?? throw new InvalidOperationException($"CatalogPackageJob '{payload.PackageJobId}' was not found.");

        var summary = new ImportRunSummary();

        try
        {
            var packagePassword = string.IsNullOrEmpty(payload.PackagePassword)
                ? payload.PackagePassword
                : secretProtector.Unprotect(payload.PackagePassword);

            ParsedCatalogPackage package;
            await using (var stream = await fileStorage.OpenReadAsync(job.StorageKey, cancellationToken))
            {
                package = await parser.ParseAsync(stream, job.Format, job.EntityType, packagePassword, cancellationToken);
            }

            package = CatalogImportCorrectionApplier.Apply(package, payload.Corrections);
            package = await CatalogImportLookupResolver.ResolveAsync(package, catalogDb, cancellationToken);

            job.ReportProgress(20);
            await context.ReportProgressAsync(20, cancellationToken);

            var plan = await CatalogImportMatcher.BuildPlanAsync(package, catalogDb, payload.SkuStrategy, cancellationToken);
            var rowOverridesByRowNumber = (payload.RowOverrides ?? [])
                .Where(o => o.EntityType == "Variant")
                .ToDictionary(o => o.RowNumber, o => o.Strategy);

            // A Stock sheet is nothing but codes (filed under variants that already exist), so it needs both switches on whatever the wizard sent.
            var options = job.EntityType == CatalogImportEntityType.Codes
                ? payload.Options with { IncludeDigitalCodes = true, IncludeVariants = true }
                : payload.Options;
            var hasSupplierWrites = options.IncludeSuppliers && plan.SupplierMappings.Count > 0;

            if (hasSupplierWrites)
            {
                await suppliersTransaction.ExecuteAsync(
                    ct => ApplyPlanAsync(job, plan, payload.Strategy, payload.SkuStrategy, rowOverridesByRowNumber, options, summary, context, ct),
                    cancellationToken);
            }
            else
            {
                await using var transaction = await catalogDb.Database.BeginTransactionAsync(cancellationToken);
                try
                {
                    await ApplyPlanAsync(job, plan, payload.Strategy, payload.SkuStrategy, rowOverridesByRowNumber, options, summary, context, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                }
                catch
                {
                    await transaction.RollbackAsync(cancellationToken);
                    throw;
                }
            }

            var resultSummary = new CatalogPackageSummary(
                summary.Created, summary.Updated, summary.Skipped, summary.Failed, summary.Errors, summary.NewVariantGroups,
                summary.Moved, summary.Replaced);
            job.MarkCompleted(null, null, JsonSerializer.Serialize(resultSummary));
            await catalogDb.SaveChangesAsync(cancellationToken);
            await context.ReportProgressAsync(100, cancellationToken);
        }
        catch (Exception ex)
        {
            // A rejected save leaves the offending rows tracked, so saving the failure on the same tracker would throw
            // again and the job would stay "Queued" forever. Drop the tracked state and record the failure cleanly.
            catalogDb.ChangeTracker.Clear();
            var failedJob = await catalogDb.CatalogPackageJobs.FirstAsync(j => j.Id == payload.PackageJobId, CancellationToken.None);
            failedJob.MarkFailed(ex is DbUpdateException
                ? "A value in the file is out of range for the database (check prices, name lengths and quantities). Nothing was imported."
                : ex.Message);
            await catalogDb.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task ApplyPlanAsync(
        CatalogPackageJob job,
        CatalogImportPlan plan,
        CatalogDuplicateStrategy strategy,
        CatalogSkuStrategy skuStrategy,
        IReadOnlyDictionary<int, CatalogDuplicateStrategy> rowOverridesByRowNumber,
        CatalogPackageOptions options,
        ImportRunSummary summary,
        IBackgroundJobContext context,
        CancellationToken cancellationToken)
    {
        var slugToId = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var collectionNameToId = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var productKeyToId = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var skuToVariantId = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var takenSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var effectiveFilterGroups = new Dictionary<Guid, IReadOnlyList<string>>();
        var knownFilterKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var takenSkus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // ---------- Categories (parents before children — iterative pass) ----------
        if (options.IncludeCategories)
        {
            (await catalogDb.Categories.AsNoTracking().Select(c => new { c.Id, c.Slug }).ToListAsync(cancellationToken))
                .ForEach(c => { slugToId[c.Slug] = c.Id; takenSlugs.Add(c.Slug); });

            var remaining = new List<CatalogImportPlanRow<ParsedCategoryRow>>(plan.Categories.Where(r => r.Status != CatalogImportRowStatus.Invalid));
            var configuresFilters = remaining.Any(r => r.Row.FilterGroups is { Count: > 0 } || r.Row.ExcludedFilterGroups is { Count: > 0 });
            if (configuresFilters)
            {
                foreach (var key in await catalogDb.ProductOptionGroups.AsNoTracking().Select(g => g.Key).Distinct().ToListAsync(cancellationToken))
                {
                    knownFilterKeys[key] = key;
                }

                foreach (var key in await catalogDb.FilterDefinitions.AsNoTracking().Select(d => d.Key).ToListAsync(cancellationToken))
                {
                    knownFilterKeys[key] = key;
                }
            }

            var progressed = true;
            while (remaining.Count > 0 && progressed)
            {
                progressed = false;
                foreach (var planRow in remaining.ToList())
                {
                    var row = planRow.Row;
                    if (!string.IsNullOrEmpty(row.ParentSlug) && !slugToId.ContainsKey(row.ParentSlug))
                    {
                        continue; // parent not resolved yet — retry next pass
                    }

                    Guid? parentId = string.IsNullOrEmpty(row.ParentSlug) ? null : slugToId[row.ParentSlug];

                    if (planRow.ExistingId is { } existingId && strategy != CatalogDuplicateStrategy.Rename)
                    {
                        if (strategy == CatalogDuplicateStrategy.Skip)
                        {
                            summary.Skipped++;
                        }
                        else
                        {
                            var existing = await catalogDb.Categories.FirstAsync(c => c.Id == existingId, cancellationToken);
                            existing.Update(row.NameAr ?? row.NameEn, row.NameEn, row.Slug, parentId);
                            ApplyCategoryState(existing, row);
                            if (configuresFilters)
                            {
                                await ApplyFilterGroupsAsync(row, parentId, existingId, effectiveFilterGroups, knownFilterKeys, cancellationToken);
                            }

                            summary.Updated++;
                        }

                        slugToId[row.Slug] = existingId;
                    }
                    else
                    {
                        var slug = planRow.ExistingId is not null
                            ? MakeUnique(row.Slug, takenSlugs)
                            : row.Slug;

                        var category = Category.Create(row.NameAr ?? row.NameEn, row.NameEn, slug, parentId);
                        ApplyCategoryState(category, row);
                        catalogDb.Categories.Add(category);
                        if (configuresFilters)
                        {
                            await ApplyFilterGroupsAsync(row, parentId, category.Id, effectiveFilterGroups, knownFilterKeys, cancellationToken);
                        }

                        slugToId[row.Slug] = category.Id;
                        slugToId[slug] = category.Id;
                        takenSlugs.Add(slug);
                        summary.Created++;
                    }

                    remaining.Remove(planRow);
                    progressed = true;
                }
            }

            foreach (var stuck in remaining)
            {
                summary.Failed++;
                summary.Errors.Add($"Category '{stuck.Row.Slug}': parent category could not be resolved.");
            }

            await catalogDb.SaveChangesAsync(cancellationToken);
        }

        // ---------- Collections (parents before children — iterative pass, mirrors Categories).
        // ponytail: parent lookup keyed by flat Name (last-write-wins on duplicate names across
        // different parents) rather than a fully-qualified path — collections are informal tags,
        // not a strict namespace like Category.Slug; revisit if same-name collisions cause confusion. ----------
        if (options.IncludeCollections)
        {
            var nameToId = collectionNameToId;
            (await catalogDb.ProductCollections.AsNoTracking().Select(c => new { c.Id, c.Name }).ToListAsync(cancellationToken))
                .ForEach(c => nameToId[c.Name] = c.Id);

            var remainingCollections = new List<CatalogImportPlanRow<ParsedCollectionRow>>(
                plan.Collections.Where(r => r.Status != CatalogImportRowStatus.Invalid));
            var progressedCollections = true;
            while (remainingCollections.Count > 0 && progressedCollections)
            {
                progressedCollections = false;
                foreach (var planRow in remainingCollections.ToList())
                {
                    var row = planRow.Row;
                    if (!string.IsNullOrEmpty(row.ParentName) && !nameToId.ContainsKey(row.ParentName))
                    {
                        continue; // parent not resolved yet — retry next pass
                    }

                    Guid? parentId = string.IsNullOrEmpty(row.ParentName) ? null : nameToId[row.ParentName];

                    if (planRow.ExistingId is { } existingId && strategy != CatalogDuplicateStrategy.Rename)
                    {
                        if (strategy == CatalogDuplicateStrategy.Skip)
                        {
                            summary.Skipped++;
                        }
                        else
                        {
                            var existing = await catalogDb.ProductCollections.FirstAsync(c => c.Id == existingId, cancellationToken);
                            existing.Update(row.Name, row.Description, row.Color, row.Icon, parentId, row.SortOrder);
                            summary.Updated++;
                        }

                        nameToId[row.Name] = existingId;
                    }
                    else
                    {
                        var collection = ProductCollection.Create(row.Name, row.Description, row.Color, row.Icon, parentId, row.SortOrder);
                        catalogDb.ProductCollections.Add(collection);
                        nameToId[row.Name] = collection.Id;
                        summary.Created++;
                    }

                    remainingCollections.Remove(planRow);
                    progressedCollections = true;
                }
            }

            foreach (var stuck in remainingCollections)
            {
                summary.Failed++;
                summary.Errors.Add($"Collection '{stuck.Row.Name}': parent collection could not be resolved.");
            }

            await catalogDb.SaveChangesAsync(cancellationToken);
        }

        job.ReportProgress(40);
        await context.ReportProgressAsync(40, cancellationToken);

        // ---------- Products (always processed — the base entity for both formats) ----------
        {
            foreach (var planRow in plan.Products)
            {
                var row = planRow.Row;
                if (planRow.Status == CatalogImportRowStatus.Invalid)
                {
                    summary.Failed++;
                    summary.Errors.Add($"Product '{row.NameEn}': {string.Join(' ', planRow.Errors)}");
                    continue;
                }

                if (planRow.ExistingId is { } knownId)
                {
                    productKeyToId[row.ImportKey] = knownId;
                    if (!string.IsNullOrWhiteSpace(row.ParentSku))
                    {
                        productKeyToId[row.ParentSku] = knownId;
                    }
                }

                if (row.Operation == CatalogImportOperation.Skip)
                {
                    summary.Skipped++;
                    continue;
                }

                if (!slugToId.TryGetValue(row.CategorySlug, out var categoryId))
                {
                    summary.Failed++;
                    summary.Errors.Add($"Product '{row.NameEn}': category '{row.CategorySlug}' could not be resolved.");
                    continue;
                }

                var additionalCategoryIds = row.AdditionalCategorySlugs
                    .Where(slug => slugToId.ContainsKey(slug))
                    .Select(slug => slugToId[slug])
                    .ToList();
                var collectionIds = (row.CollectionNames ?? [])
                    .Where(name => collectionNameToId.ContainsKey(name))
                    .Select(name => collectionNameToId[name])
                    .ToList();

                if (planRow.ExistingId is { } existingId && strategy != CatalogDuplicateStrategy.Rename)
                {
                    productKeyToId[row.ImportKey] = existingId;
                    if (strategy == CatalogDuplicateStrategy.Skip)
                    {
                        summary.Skipped++;
                    }
                    else
                    {
                        var existing = await catalogDb.Products.FirstAsync(p => p.Id == existingId, cancellationToken);
                        var descriptionEn = strategy == CatalogDuplicateStrategy.Merge
                            ? (string.IsNullOrWhiteSpace(row.DescriptionEn) ? existing.DescriptionEn : row.DescriptionEn)
                            : row.DescriptionEn ?? existing.DescriptionEn;
                        existing.Update(row.NameAr ?? existing.NameAr, row.NameEn, row.DescriptionAr ?? existing.DescriptionAr, descriptionEn);
                        existing.ChangePrice(row.Price ?? existing.Price);
                        if (row.AdditionalDescriptionEn is not null || row.AdditionalDescriptionAr is not null)
                        {
                            existing.SetAdditionalDescription(row.AdditionalDescriptionEn, row.AdditionalDescriptionAr);
                        }

                        ApplyRequestedStatus(existing, row.Status);
                        if (row.SortOrder is { } productSortOrder)
                        {
                            existing.SetSortOrder(productSortOrder);
                        }

                        if (!string.IsNullOrWhiteSpace(row.ParentSku))
                        {
                            existing.SetParentSku(row.ParentSku);
                        }

                        ClearProductFields(existing, row.ClearFields);
                        if (additionalCategoryIds.Count > 0)
                        {
                            existing.SetAdditionalCategories(additionalCategoryIds);
                        }

                        if (collectionIds.Count > 0)
                        {
                            existing.SetCollections(collectionIds);
                        }

                        summary.Updated++;
                    }
                }
                else
                {
                    var product = Product.Create(
                        row.NameAr ?? row.NameEn, row.NameEn, row.DescriptionAr ?? string.Empty, row.DescriptionEn ?? string.Empty,
                        row.Price ?? 0m, categoryId);
                    product.SetInitialStock(row.StockQuantity);
                    product.SetAdditionalDescription(row.AdditionalDescriptionEn, row.AdditionalDescriptionAr);
                    product.SetParentSku(row.ParentSku);
                    if (row.SortOrder is { } newProductSortOrder)
                    {
                        product.SetSortOrder(newProductSortOrder);
                    }

                    product.SetParentProduct(row.IsParent);
                    ApplyRequestedStatus(product, row.Status);
                    if (additionalCategoryIds.Count > 0)
                    {
                        product.SetAdditionalCategories(additionalCategoryIds);
                    }

                    if (collectionIds.Count > 0)
                    {
                        product.SetCollections(collectionIds);
                    }

                    catalogDb.Products.Add(product);
                    productKeyToId[row.ImportKey] = product.Id;
                    if (!string.IsNullOrWhiteSpace(row.ParentSku))
                    {
                        productKeyToId[row.ParentSku] = product.Id;
                    }

                    summary.Created++;
                }
            }

            await catalogDb.SaveChangesAsync(cancellationToken);
        }

        job.ReportProgress(50);
        await context.ReportProgressAsync(50, cancellationToken);

        // ---------- Variant groups / options (parents-before-children for nested groups —
        // must be resolved before Variants, since a variant's SelectedOptionValues reference them
        // by name; ProductOptionGroups/ProductOptions were previously matched/reported but never
        // actually persisted here, even for .hambox imports). ----------
        // Keyed by normalized GroupKey (trimmed + uppercased) so a re-typed or differently-cased
        // GroupKey reuses the same Variant Group instead of creating a near-duplicate.
        var groupKeyToId = new Dictionary<(Guid ProductId, string Key), Guid>();
        var optionValueToId = new Dictionary<(Guid ProductId, string Value), Guid>();

        if (options.IncludeVariants)
        {
            (await catalogDb.ProductOptionGroups.AsNoTracking().Select(g => new { g.Id, g.ProductId, g.Key }).ToListAsync(cancellationToken))
                .ForEach(g => groupKeyToId[(g.ProductId, NormalizeGroupKey(g.Key))] = g.Id);
            (await catalogDb.ProductOptions.AsNoTracking()
                .Join(catalogDb.ProductOptionGroups.AsNoTracking(), o => o.OptionGroupId, g => g.Id, (o, g) => new { o.Id, o.Value, g.ProductId })
                .ToListAsync(cancellationToken))
                .ForEach(o => optionValueToId[(o.ProductId, o.Value)] = o.Id);

            var remainingGroups = new List<CatalogImportPlanRow<ParsedOptionGroupRow>>(plan.OptionGroups.Where(r => r.Status != CatalogImportRowStatus.Invalid));
            var progressedGroups = true;
            while (remainingGroups.Count > 0 && progressedGroups)
            {
                progressedGroups = false;
                foreach (var planRow in remainingGroups.ToList())
                {
                    var row = planRow.Row;
                    if (!productKeyToId.TryGetValue(row.ProductImportKey, out var productId))
                    {
                        continue; // product not resolved yet (or never will be) — reported as stuck below
                    }

                    if (!string.IsNullOrEmpty(row.ParentKey) && !groupKeyToId.ContainsKey((productId, NormalizeGroupKey(row.ParentKey))))
                    {
                        continue; // parent group not resolved yet — retry next pass
                    }

                    Guid? parentGroupId = string.IsNullOrEmpty(row.ParentKey) ? null : groupKeyToId[(productId, NormalizeGroupKey(row.ParentKey))];

                    if (!groupKeyToId.ContainsKey((productId, NormalizeGroupKey(row.Key))))
                    {
                        var group = ProductOptionGroup.Create(productId, row.Key, row.DisplayName, row.SortOrder, row.IsRequired, parentGroupId, row.DisplayNameAr);
                        catalogDb.ProductOptionGroups.Add(group);
                        groupKeyToId[(productId, NormalizeGroupKey(row.Key))] = group.Id;
                        summary.Created++;
                        summary.NewVariantGroups.Add($"{row.DisplayName} ({row.Key})");
                    }

                    remainingGroups.Remove(planRow);
                    progressedGroups = true;
                }
            }

            foreach (var stuck in remainingGroups)
            {
                summary.Failed++;
                summary.Errors.Add($"Variant group '{stuck.Row.Key}': product or parent group could not be resolved.");
            }

            await catalogDb.SaveChangesAsync(cancellationToken);

            foreach (var planRow in plan.Options)
            {
                var row = planRow.Row;
                if (planRow.Status == CatalogImportRowStatus.Invalid)
                {
                    summary.Failed++;
                    summary.Errors.Add($"Variant option '{row.Value}': {string.Join(' ', planRow.Errors)}");
                    continue;
                }

                if (!productKeyToId.TryGetValue(row.ProductImportKey, out var productId)
                    || !groupKeyToId.TryGetValue((productId, NormalizeGroupKey(row.GroupKey)), out var groupId))
                {
                    summary.Failed++;
                    summary.Errors.Add($"Variant option '{row.Value}': variant group '{row.GroupKey}' could not be resolved.");
                    continue;
                }

                if (!optionValueToId.ContainsKey((productId, row.Value)))
                {
                    var option = ProductOption.Create(groupId, row.Value, row.Label, row.SortOrder, null, row.LabelAr);
                    catalogDb.ProductOptions.Add(option);
                    optionValueToId[(productId, row.Value)] = option.Id;
                    summary.Created++;
                }
            }

            await catalogDb.SaveChangesAsync(cancellationToken);
        }

        job.ReportProgress(60);
        await context.ReportProgressAsync(60, cancellationToken);

        // ---------- Variants ----------
        if (options.IncludeVariants)
        {
            (await catalogDb.ProductVariants.AsNoTracking().Select(v => new { v.Id, v.Sku }).ToListAsync(cancellationToken))
                .ForEach(v => { skuToVariantId[v.Sku] = v.Id; takenSkus.Add(v.Sku); });

            foreach (var planRow in plan.Variants)
            {
                var row = planRow.Row;
                var label = row.Sku ?? $"row {row.RowNumber}";
                if (planRow.Status == CatalogImportRowStatus.Invalid)
                {
                    summary.Failed++;
                    summary.Errors.Add($"Variant '{label}': {string.Join(' ', planRow.Errors)}");
                    continue;
                }

                if (!productKeyToId.TryGetValue(row.ProductImportKey, out var productId))
                {
                    summary.Failed++;
                    summary.Errors.Add($"Variant '{label}': product '{row.ProductImportKey}' could not be resolved.");
                    continue;
                }

                if (planRow.Status == CatalogImportRowStatus.Skip)
                {
                    summary.Skipped++;
                    continue;
                }

                var selectedValues = (row.SelectedOptionPairs is { Count: > 0 } ? row.SelectedOptionPairs.Select(p => p.Value) : row.SelectedOptionValues).ToList();
                var optionIds = selectedValues
                    .Where(v => optionValueToId.ContainsKey((productId, v)))
                    .Select(v => optionValueToId[(productId, v)])
                    .ToList();

                var rowStrategy = rowOverridesByRowNumber.TryGetValue(row.RowNumber, out var overrideStrategy) ? overrideStrategy : strategy;
                var explicitOperation = row.Operation != CatalogImportOperation.Auto;

                if (planRow.ExistingId is { } existingId && (rowStrategy != CatalogDuplicateStrategy.Rename || explicitOperation))
                {
                    skuToVariantId[row.Sku!] = existingId;
                    if (rowStrategy == CatalogDuplicateStrategy.Skip && !explicitOperation)
                    {
                        summary.Skipped++;
                    }
                    else
                    {
                        var existing = await catalogDb.ProductVariants.FirstAsync(v => v.Id == existingId, cancellationToken);
                        var inheritedPrice = await catalogDb.Products.Where(p => p.Id == existing.ProductId).Select(p => p.Price).FirstOrDefaultAsync(cancellationToken);
                        var status = !string.IsNullOrWhiteSpace(row.Status) && Enum.TryParse<ProductVariantStatus>(row.Status, out var parsedStatus) ? parsedStatus : existing.Status;
                        var sortOrder = row.SortOrder ?? existing.SortOrder;

                        if (existing.ProductId != productId || row.Operation == CatalogImportOperation.Move)
                        {
                            existing.MoveToProduct(productId, row.PriceOverride ?? existing.PriceOverride ?? inheritedPrice, sortOrder);
                            summary.Moved++;
                        }

                        existing.Update(
                            row.Sku!, existing.PlanId, row.PriceOverride ?? existing.PriceOverride, row.ComparePrice ?? existing.ComparePrice,
                            sortOrder, status, existing.IsVisible, existing.MembershipPlanId, row.LowStockThreshold,
                            existing.CostPrice, existing.MemberPrice);

                        if (row.ReplaceOptions || row.Operation == CatalogImportOperation.Replace)
                        {
                            existing.SetOptions(optionIds);
                            summary.Replaced++;
                        }
                        else if (optionIds.Count > 0)
                        {
                            existing.SetOptions(optionIds);
                        }

                        if (row.Description is not null)
                        {
                            existing.SetDescription(ToHtml(row.Description), false);
                        }

                        ClearProductVariantFields(existing, row.ClearFields);

                        if (planRow.Status != CatalogImportRowStatus.Move && planRow.Status != CatalogImportRowStatus.Replace)
                        {
                            summary.Updated++;
                        }
                    }
                }
                else
                {
                    // Sku strategy: UseImportedSku/GenerateMissingOnly-with-a-value keep the file's
                    // Sku (renamed on a Rename-strategy collision); otherwise a fresh one is generated
                    // via the same helper the manual "Generate Variants" admin action uses.
                    var providesOwnSku = !string.IsNullOrWhiteSpace(row.Sku)
                        && (skuStrategy != CatalogSkuStrategy.AutoGenerate);
                    var sku = providesOwnSku
                        ? (planRow.ExistingId is not null ? MakeUnique(row.Sku!, takenSkus) : row.Sku!)
                        : VariantCombinationHelper.BuildSku(productId.ToString("N")[..8].ToUpperInvariant(), selectedValues, takenSkus);

                    var variant = ProductVariant.Create(productId, sku, null, row.PriceOverride, row.ComparePrice, row.SortOrder ?? 0, row.LowStockThreshold);
                    if (optionIds.Count > 0)
                    {
                        variant.SetOptions(optionIds);
                    }

                    if (row.Description is not null)
                    {
                        variant.SetDescription(ToHtml(row.Description), false);
                    }

                    ApplyRequestedVariantStatus(variant, row.Status);

                    catalogDb.ProductVariants.Add(variant);
                    if (!string.IsNullOrWhiteSpace(row.Sku))
                    {
                        skuToVariantId[row.Sku] = variant.Id;
                    }

                    if (providesOwnSku)
                    {
                        takenSkus.Add(sku);
                    }

                    summary.Created++;
                }
            }

            await catalogDb.SaveChangesAsync(cancellationToken);

            await catalogDb.SaveChangesAsync(cancellationToken);
        }

        job.ReportProgress(75);
        await context.ReportProgressAsync(75, cancellationToken);

        // ---------- Digital codes ----------
        if (options.IncludeDigitalCodes)
        {
            var batchByVariantAndName = new Dictionary<(Guid VariantId, string Name), InventoryBatch>();

            foreach (var planRow in plan.Codes)
            {
                var row = planRow.Row;
                if (planRow.Status == CatalogImportRowStatus.Invalid)
                {
                    summary.Failed++;
                    summary.Errors.Add($"Code for '{row.VariantSku}': {string.Join(' ', planRow.Errors)}");
                    continue;
                }

                if (planRow.Status == CatalogImportRowStatus.Duplicate)
                {
                    // A digital code's value is its identity — Skip/Update/Merge all mean "leave it alone";
                    // only Rename (treated as "import as a new code anyway") re-adds it.
                    if (strategy != CatalogDuplicateStrategy.Rename)
                    {
                        summary.Skipped++;
                        continue;
                    }
                }

                if (!skuToVariantId.TryGetValue(row.VariantSku, out var variantId))
                {
                    summary.Failed++;
                    summary.Errors.Add($"Code for '{row.VariantSku}': variant could not be resolved.");
                    continue;
                }

                var batchName = row.BatchName ?? "Imported";
                if (!batchByVariantAndName.TryGetValue((variantId, batchName), out var batch))
                {
                    batch = InventoryBatch.Create(variantId, batchName, null, null, row.Currency, row.PurchaseCost ?? 0);
                    catalogDb.InventoryBatches.Add(batch);
                    batchByVariantAndName[(variantId, batchName)] = batch;
                }

                var code = DigitalInventoryCode.Create(
                    variantId, batch.Id, row.Code, null, row.SerialNumber, row.Pin, row.PurchaseCost, null, row.Currency,
                    row.Notes, row.ExpirationDate);
                catalogDb.DigitalInventoryCodes.Add(code);
                batch.RecordImport(1);
                summary.Created++;
            }

            await catalogDb.SaveChangesAsync(cancellationToken);
        }

        job.ReportProgress(90);
        await context.ReportProgressAsync(90, cancellationToken);

        // ---------- Prices (the Pricing sheet) ----------
        await ApplyPricesAsync(plan.Prices ?? [], summary, cancellationToken);

        // ---------- Supplier mappings (best-effort: missing supplier = non-fatal warning) ----------
        if (options.IncludeSuppliers)
        {
            var supplierCodes = plan.SupplierMappings.Select(r => r.Row.SupplierCode).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var supplierIdByCode = await suppliersDb.Suppliers.AsNoTracking()
                .Where(s => supplierCodes.Contains(s.Code))
                .ToDictionaryAsync(s => s.Code, s => s.Id, StringComparer.OrdinalIgnoreCase, cancellationToken);

            foreach (var planRow in plan.SupplierMappings)
            {
                var row = planRow.Row;
                if (!supplierIdByCode.TryGetValue(row.SupplierCode, out var supplierId)
                    || !productKeyToId.TryGetValue(row.ProductImportKey, out var productId))
                {
                    summary.Errors.Add($"Supplier mapping for '{row.ExternalProductId}': supplier or product not found — skipped.");
                    summary.Skipped++;
                    continue;
                }

                var mapping = SupplierProductMapping.Create(
                    supplierId, productId, row.ExternalProductId, row.ExternalSku, null, row.BuyingPrice, row.Currency, row.Priority);
                suppliersDb.SupplierProductMappings.Add(mapping);
                summary.Created++;
            }

            await suppliersDb.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>Applies a client-layout category row's status and descriptions. A row from an older layout (no status) leaves the state alone.</summary>
    private static void ApplyCategoryState(Category category, ParsedCategoryRow row)
    {
        if (row.DescriptionEn is not null)
        {
            category.SetDescription(ToHtml(row.DescriptionEn));
        }

        if (row.DescriptionAr is not null)
        {
            category.SetDescriptionAr(row.DescriptionAr);
        }

        if (row.Status is null)
        {
            return;
        }

        if (row.Status.Equals("Draft", StringComparison.OrdinalIgnoreCase))
        {
            category.SetDraft(true);
        }
        else if (row.Status.Equals("Inactive", StringComparison.OrdinalIgnoreCase))
        {
            category.SetDraft(false);
            if (category.IsActive)
            {
                category.Deactivate();
            }
        }
        else
        {
            category.SetDraft(false);
            if (!category.IsActive)
            {
                category.Activate();
            }
        }
    }

    /// <summary>
    /// A category's filter list is what it inherits (its parent's, else the store default) plus its <c>FilterGroups</c> minus
    /// its <c>ExcludedFilterGroups</c>. A category that names neither keeps inheriting; one that names either gets its own list.
    /// </summary>
    private async Task ApplyFilterGroupsAsync(
        ParsedCategoryRow row,
        Guid? parentId,
        Guid categoryId,
        Dictionary<Guid, IReadOnlyList<string>> effectiveById,
        IReadOnlyDictionary<string, string> knownKeys,
        CancellationToken cancellationToken)
    {
        var inherited = await InheritedFilterGroupsAsync(parentId, effectiveById, cancellationToken);
        var include = (row.FilterGroups ?? []).Select(k => knownKeys.GetValueOrDefault(k, k)).ToList();
        var exclude = new HashSet<string>((row.ExcludedFilterGroups ?? []).Select(k => knownKeys.GetValueOrDefault(k, k)), StringComparer.OrdinalIgnoreCase);
        if (include.Count == 0 && exclude.Count == 0)
        {
            effectiveById[categoryId] = inherited;
            return;
        }

        var effective = inherited.Concat(include).Where(k => !exclude.Contains(k)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        catalogDb.CategoryFacetSettings.RemoveRange(await catalogDb.CategoryFacetSettings.Where(s => s.CategoryId == categoryId).ToListAsync(cancellationToken));
        for (var order = 0; order < effective.Count; order++)
        {
            catalogDb.CategoryFacetSettings.Add(CategoryFacetSetting.Create(categoryId, effective[order], null, null, order, true));
        }

        effectiveById[categoryId] = effective;
    }

    private async Task<IReadOnlyList<string>> InheritedFilterGroupsAsync(
        Guid? categoryId, Dictionary<Guid, IReadOnlyList<string>> effectiveById, CancellationToken cancellationToken)
    {
        var visited = new HashSet<Guid>();
        var current = categoryId;
        while (current is { } id && visited.Add(id))
        {
            if (effectiveById.TryGetValue(id, out var known))
            {
                return known;
            }

            var own = await VisibleGroupsAsync(id, cancellationToken);
            if (own.Count > 0)
            {
                return own;
            }

            current = await catalogDb.Categories.AsNoTracking().Where(c => c.Id == id).Select(c => c.ParentId).FirstOrDefaultAsync(cancellationToken);
        }

        return await VisibleGroupsAsync(CategoryFacetSetting.DefaultCategoryId, cancellationToken);
    }

    private async Task<IReadOnlyList<string>> VisibleGroupsAsync(Guid categoryId, CancellationToken cancellationToken) =>
        await catalogDb.CategoryFacetSettings.AsNoTracking()
            .Where(s => s.CategoryId == categoryId && s.IsVisible)
            .OrderBy(s => s.SortOrder)
            .Select(s => s.GroupKey)
            .ToListAsync(cancellationToken);

    /// <summary>A sheet cell is plain text, or HTML written by our own export: either way what is stored is sanitized HTML.</summary>
    private static string ToHtml(string text) =>
        text.TrimStart().StartsWith('<')
            ? ProductOptionDescriptionSanitizer.Sanitize(text) ?? string.Empty
            : $"<p>{WebUtility.HtmlEncode(text)}</p>";

    private static void ApplyRequestedVariantStatus(ProductVariant variant, string? statusText)
    {
        if (!Enum.TryParse<ProductVariantStatus>(statusText, ignoreCase: true, out var status))
        {
            return;
        }

        switch (status)
        {
            case ProductVariantStatus.Active:
                variant.Activate();
                break;
            case ProductVariantStatus.Inactive:
                variant.Deactivate();
                break;
            case ProductVariantStatus.Archived:
                variant.Archive();
                break;
        }
    }

    private async Task ApplyPricesAsync(
        IReadOnlyList<CatalogImportPlanRow<ParsedPriceRow>> prices, ImportRunSummary summary, CancellationToken cancellationToken)
    {
        var rates = CatalogPriceApplier.NeedsRates(prices)
            ? (await exchangeRates.GetRatesAsync(cancellationToken)).Rates
            : new Dictionary<string, decimal>();
        var result = await CatalogPriceApplier.ApplyAsync(catalogDb, prices, rates, cancellationToken);
        summary.Updated += result.Updated;
        summary.Skipped += result.Skipped;
        summary.Failed += result.Errors.Count;
        summary.Errors.AddRange(result.Errors);
    }

    private async Task GenerateCombinatorialVariantsAsync(
        Guid productId,
        HashSet<string> takenSkus,
        ImportRunSummary summary,
        CancellationToken cancellationToken)
    {
        var groups = await catalogDb.ProductOptionGroups
            .Include(g => g.Options)
            .Where(g => g.ProductId == productId)
            .OrderBy(g => g.SortOrder)
            .ToListAsync(cancellationToken);

        var combinations = VariantCombinationHelper.Expand(groups);
        if (combinations.Count == 0)
        {
            return;
        }

        var optionLookup = groups.SelectMany(g => g.Options).ToDictionary(o => o.Id);

        var existingVariants = await catalogDb.ProductVariants
            .Include(v => v.SelectedOptions)
            .Where(v => v.ProductId == productId && !v.IsDeleted)
            .ToListAsync(cancellationToken);

        var existingKeys = existingVariants
            .Select(v => VariantCombinationHelper.NormalizeCombinationKey(v.SelectedOptions.Select(o => o.OptionId)))
            .ToHashSet();

        var product = await catalogDb.Products.AsNoTracking().FirstAsync(p => p.Id == productId, cancellationToken);
        var productPrefix = productId.ToString("N")[..8].ToUpperInvariant();
        var sortOrder = existingVariants.Count > 0 ? existingVariants.Max(v => v.SortOrder) + 1 : 0;

        foreach (var combination in combinations)
        {
            if (!existingKeys.Add(VariantCombinationHelper.NormalizeCombinationKey(combination)))
            {
                continue;
            }

            var optionValues = combination.Select(id => optionLookup[id].Value).ToList();
            var sku = VariantCombinationHelper.BuildSku(productPrefix, optionValues, takenSkus);
            var variant = ProductVariant.Create(productId, sku, priceOverride: product.Price, sortOrder: sortOrder++);
            variant.SetOptions(combination);
            catalogDb.ProductVariants.Add(variant);
            summary.Created++;
        }
    }

    private static void ClearProductVariantFields(ProductVariant variant, IReadOnlyList<string>? clearFields)
    {
        foreach (var field in clearFields ?? [])
        {
            if (field.Trim().Equals("DESCRIPTION", StringComparison.OrdinalIgnoreCase))
            {
                variant.SetDescription(null, false);
            }
        }
    }

    private static void ClearProductFields(Product product, IReadOnlyList<string>? clearFields)
    {
        foreach (var field in clearFields ?? [])
        {
            switch (field.Trim().ToUpperInvariant())
            {
                case "DESCRIPTION":
                    product.Update(product.NameAr, product.NameEn, string.Empty, string.Empty);
                    break;
                case "ADDITIONALDESCRIPTION":
                    product.SetAdditionalDescription(null, null);
                    break;
            }
        }
    }

    /// <summary>
    /// Applies the import file's Status column (Draft/Active/Inactive/Archived), if present and
    /// recognized, via the product's own lifecycle methods so their transition guards still apply.
    /// Previously parsed into <see cref="ParsedProductRow.Status"/> but never used here, so every
    /// imported product silently stayed Draft regardless of what the file said.
    /// </summary>
    private static void ApplyRequestedStatus(Product product, string? statusText)
    {
        // An import never makes a product live: at this point its variants and prices don't exist yet, so it could
        // not be sold. "Active" rows stay as they are and are published afterwards through the guarded publish action.
        if (string.IsNullOrWhiteSpace(statusText)
            || !Enum.TryParse<ProductStatus>(statusText, ignoreCase: true, out var desired)
            || desired == ProductStatus.Active
            || product.Status == desired)
        {
            return;
        }

        switch (desired)
        {
            case ProductStatus.Inactive when product.Status == ProductStatus.Active:
                product.Deactivate();
                break;
            case ProductStatus.Archived:
                product.Archive();
                break;
        }
    }

    private static string NormalizeGroupKey(string key) => key.Trim().ToUpperInvariant();

    private static string MakeUnique(string baseValue, HashSet<string> taken)
    {
        var candidate = $"{baseValue}-imported";
        var suffix = 2;
        while (!taken.Add(candidate))
        {
            candidate = $"{baseValue}-imported-{suffix++}";
        }

        return candidate;
    }

    private sealed class ImportRunSummary
    {
        public int Created { get; set; }
        public int Updated { get; set; }
        public int Skipped { get; set; }
        public int Moved { get; set; }
        public int Replaced { get; set; }
        public int Failed { get; set; }
        public List<string> Errors { get; } = [];
        public List<string> NewVariantGroups { get; } = [];
    }
}
