using System.Net;
using System.Text.Json;
using HAMBOX.Application.Abstractions;
using HAMBOX.Application.BackgroundJobs;
using HAMBOX.Application.Variants;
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
using HAMBOX.Modules.Catalog.Application.Features.History;
using HAMBOX.Modules.Catalog.Domain.History;
using HAMBOX.Modules.Catalog.Infrastructure.History;
using HAMBOX.Modules.Catalog.Infrastructure.Persistence;
using HAMBOX.Infrastructure.Currency;
using HAMBOX.Modules.Suppliers.Application.Abstractions;
using HAMBOX.Modules.Suppliers.Domain.Suppliers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HAMBOX.Modules.Catalog.Infrastructure.BackgroundJobs;

/// <summary>
/// Applies a validated <see cref="ParsedCatalogPackage"/> to the database inside one transaction —
/// Catalog-only writes use a plain <see cref="CatalogDbContext"/> transaction (one schema, already
/// atomic); a package that also carries supplier mappings additionally enlists Suppliers'
/// <c>SuppliersDbContext</c> via <see cref="ICatalogSuppliersTransactionService"/>. Any unhandled
/// exception rolls back everything — "never leave partial imports" is enforced here, not by best effort. The plan is built by
/// the same <see cref="CatalogImportPlanner"/> call the validation screen used, and this class only applies each row's decision.
/// </summary>
internal sealed class ExecuteCatalogImportJobHandler(
    IBackgroundJobSerializer serializer,
    CatalogDbContext catalogDb,
    ISuppliersDbContext suppliersDb,
    ICatalogSuppliersTransactionService suppliersTransaction,
    IFileStorage fileStorage,
    ICatalogImportParser parser,
    ICatalogPackageSecretProtector secretProtector,
    CurrencyExchangeRateService exchangeRates,
    IVariantSupplierLinkMover supplierLinks,
    ICommerceVariantRelocator commerceRelocator,
    CatalogOperationContext operation,
    ILogger<ExecuteCatalogImportJobHandler> logger)
    : BackgroundJobHandlerBase<ExecuteCatalogImportJobPayload>(serializer)
{
    public override string JobType => CatalogJobTypes.ImportPackage;

    public override async Task HandleAsync(
        ExecuteCatalogImportJobPayload payload, IBackgroundJobContext context, CancellationToken cancellationToken)
    {
        var job = await catalogDb.CatalogPackageJobs.FirstOrDefaultAsync(j => j.Id == payload.PackageJobId, cancellationToken)
            ?? throw new InvalidOperationException($"CatalogPackageJob '{payload.PackageJobId}' was not found.");

        if (job.Status == CatalogPackageJobStatus.Completed)
        {
            return; // a retry of a run that already committed must not import the file a second time
        }

        var summary = new ImportRunSummary();
        operation.Name = "CatalogImport";
        operation.Source = CatalogOperationSource.Import;
        operation.UserId = job.CreatedBy;
        operation.PackageJobId = job.Id;
        operation.FileName = job.FileName;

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

            job.ReportProgress(20);
            await context.ReportProgressAsync(20, cancellationToken);

            var plan = await CatalogImportPlanner.PlanAsync(
                package, catalogDb, payload.SkuStrategy, payload.Mode, payload.Strategy, payload.Corrections, payload.RowOverrides, cancellationToken);
            if (payload.ExpectedFingerprint is { Length: > 0 } expected
                && CatalogImportMatcher.ToReport(job.Id, job.Format, job.EntityType, plan).Fingerprint != expected)
            {
                throw new CatalogImportBlockedException(
                    "The catalog changed after this file was checked, so nothing was imported. Check the file again to see what it would do now.");
            }

            // A Stock sheet is nothing but codes (filed under variants that already exist), so it needs both switches on whatever the wizard sent.
            var options = job.EntityType == CatalogImportEntityType.Codes
                ? payload.Options with { IncludeDigitalCodes = true, IncludeVariants = true }
                : payload.Options;
            var hasSupplierWrites = (options.IncludeSuppliers && plan.SupplierMappings.Count > 0)
                || plan.Variants.Any(v => v.Status == CatalogImportRowStatus.Move);

            async Task RunAsync(CancellationToken ct)
            {
                await ApplyPlanAsync(job, plan, payload.SkuStrategy, options, summary, context, ct);
                if (summary.Failed > 0 && !payload.AllowPartial)
                {
                    throw new CatalogImportBlockedException(
                        $"{summary.Failed} row{(summary.Failed == 1 ? " has" : "s have")} errors, so nothing was imported. Fix them, or approve importing only the valid rows. "
                        + string.Join(" ", summary.Errors.Take(5)));
                }

                await MoveLinkedRecordsAsync(summary.Moves, ct);

                // Saved in the same transaction: the job is marked done exactly when its changes are.
                job.MarkCompleted(null, null, JsonSerializer.Serialize(new CatalogPackageSummary(
                    summary.Created, summary.Updated, summary.Skipped, summary.Failed, summary.Errors, summary.NewVariantGroups,
                    summary.Moved, summary.Replaced)));
                await catalogDb.SaveChangesAsync(ct);
            }

            if (hasSupplierWrites)
            {
                await suppliersTransaction.ExecuteAsync(RunAsync, cancellationToken);
            }
            else
            {
                await using var transaction = await catalogDb.Database.BeginTransactionAsync(cancellationToken);
                try
                {
                    await RunAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                }
                catch
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    throw;
                }
            }

            await RelocateCartsAsync(summary.Moves);
            await context.ReportProgressAsync(100, cancellationToken);
        }
        catch (Exception ex)
        {
            // A rejected save leaves the offending rows tracked, so saving the failure on the same tracker would throw
            // again and the job would stay "Queued" forever. Drop the tracked state and record the failure cleanly.
            catalogDb.ChangeTracker.Clear();
            var failedJob = await catalogDb.CatalogPackageJobs.FirstAsync(j => j.Id == payload.PackageJobId, CancellationToken.None);
            failedJob.MarkFailed(CatalogImportFailure.Describe(ex));
            await catalogDb.SaveChangesAsync(CancellationToken.None);
            if (ex is not CatalogImportBlockedException)
            {
                throw;
            }
        }
    }

    /// <summary>
    /// What else names the old product of a moved variant follows it, in the same transaction: supplier routing looks a
    /// variant up by product, so a mapping left behind would stop its delivery.
    /// </summary>
    private async Task MoveLinkedRecordsAsync(IReadOnlyList<VariantMove> moves, CancellationToken cancellationToken)
    {
        if (moves.Count == 0)
        {
            return;
        }

        var target = moves.ToDictionary(m => m.VariantId, m => m.ToProductId);
        foreach (var ids in target.Keys.Chunk(1000))
        {
            foreach (var instructions in await catalogDb.ProductInstructions
                         .Where(i => i.VariantId != null && ids.Contains(i.VariantId.Value)).ToListAsync(cancellationToken))
            {
                instructions.MoveToProduct(target[instructions.VariantId!.Value]);
            }
        }

        await supplierLinks.MoveAsync(moves, cancellationToken, sourcesRemain: true);
        await PointOldLinksAsync(moves, cancellationToken);
    }

    /// <summary>A product that these moves left without variants leads to where they went, as long as that is one place; one that got some stands for itself again.</summary>
    private async Task PointOldLinksAsync(IReadOnlyList<VariantMove> moves, CancellationToken cancellationToken)
    {
        var went = moves.ToLookup(m => m.FromProductId, m => m.ToProductId);
        foreach (var ids in moves.SelectMany(m => new[] { m.FromProductId, m.ToProductId }).Distinct().Chunk(1000))
        {
            var selling = await catalogDb.ProductVariants.Where(v => ids.Contains(v.ProductId)).Select(v => v.ProductId).Distinct().ToListAsync(cancellationToken);
            foreach (var product in await catalogDb.Products.Where(p => ids.Contains(p.Id)).ToListAsync(cancellationToken))
            {
                var targets = went[product.Id].Distinct().ToList();
                product.SetMovedTo(!selling.Contains(product.Id) && targets.Count == 1 ? targets[0] : null);
            }
        }
    }

    /// <summary>Carts and alerts are operational, not catalog data: the import has committed, so a failure here is logged and can be repeated.</summary>
    private async Task RelocateCartsAsync(IReadOnlyList<VariantMove> moves)
    {
        foreach (var move in moves)
        {
            try
            {
                await commerceRelocator.MoveVariantAsync(move.VariantId, move.ToProductId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Import moved variant {VariantId} but could not update its cart/alert rows", move.VariantId);
            }
        }
    }

    private async Task ApplyPlanAsync(
        CatalogPackageJob job,
        CatalogImportPlan plan,
        CatalogSkuStrategy skuStrategy,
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

            FailInvalid(plan.Categories, r => $"Category '{r.Slug}'", summary);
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

                    if (planRow.ExistingId is { } existingId && planRow.Status != CatalogImportRowStatus.New)
                    {
                        if (planRow.Status is CatalogImportRowStatus.Skip or CatalogImportRowStatus.Duplicate)
                        {
                            summary.Skipped++;
                        }
                        else
                        {
                            var existing = await catalogDb.Categories.FirstAsync(c => c.Id == existingId, cancellationToken);
                            // A blank cell keeps what is there: the Arabic name, the parent (unless cleared by name) and so on.
                            var newParent = parentId ?? (CatalogImportText.Names(row.ClearFields, "ParentCategoryKey", "ParentSlug") ? null : existing.ParentId);
                            existing.Update(row.NameAr ?? existing.NameAr, string.IsNullOrWhiteSpace(row.NameEn) ? existing.NameEn : row.NameEn, existing.Slug, newParent);
                            ApplyCategoryState(existing, row);
                            if (configuresFilters)
                            {
                                await ApplyFilterGroupsAsync(row, newParent, existingId, effectiveFilterGroups, knownFilterKeys, cancellationToken);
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
                        category.Deactivate(); // a new category is shown to customers only when its row says Active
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

            FailInvalid(plan.Collections, r => $"Collection '{r.Name}'", summary);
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

                    if (planRow.ExistingId is { } existingId && planRow.Status != CatalogImportRowStatus.New)
                    {
                        if (planRow.Status is CatalogImportRowStatus.Skip or CatalogImportRowStatus.Duplicate)
                        {
                            summary.Skipped++;
                        }
                        else
                        {
                            var existing = await catalogDb.ProductCollections.FirstAsync(c => c.Id == existingId, cancellationToken);
                            existing.Update(
                                row.Name, row.Description ?? existing.Description, row.Color ?? existing.Color, row.Icon ?? existing.Icon,
                                parentId, row.SortOrder ?? existing.SortOrder);
                            summary.Updated++;
                        }

                        nameToId[row.Name] = existingId;
                    }
                    else
                    {
                        var collection = ProductCollection.Create(row.Name, row.Description, row.Color, row.Icon, parentId, row.SortOrder ?? 0);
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
        var productIndex = await catalogDb.Products.AsNoTracking().Select(p => new { p.Id, p.ParentSku }).ToListAsync(cancellationToken);
        var lookup = new CatalogProductLookup(productIndex.Select(p => (p.Id, p.ParentSku)));
        var takenParentSkus = productIndex.Select(p => p.ParentSku).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        Guid? ProductId(string reference) => productKeyToId.TryGetValue(reference, out var id) ? id : lookup.Find(reference);

        {
            FailInvalid(plan.Products, r => $"Product '{r.ParentSku ?? r.NameEn}'", summary);
            var updating = plan.Products
                .Where(r => r.Status == CatalogImportRowStatus.Updated && r.ExistingId is not null)
                .Select(r => r.ExistingId!.Value).ToList();
            var loaded = await catalogDb.Products
                .Include(p => p.AdditionalCategories)
                .Include(p => p.Collections)
                .Where(p => updating.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, cancellationToken);

            foreach (var planRow in plan.Products.Where(r => r.Status != CatalogImportRowStatus.Invalid))
            {
                var row = planRow.Row;
                if (planRow.ExistingId is { } knownId && planRow.Status != CatalogImportRowStatus.New)
                {
                    MapProduct(row, knownId);
                    if (planRow.Status is CatalogImportRowStatus.Skip or CatalogImportRowStatus.Duplicate)
                    {
                        summary.Skipped++;
                        continue;
                    }
                }

                Guid? categoryId = null;
                if (!string.IsNullOrWhiteSpace(row.CategorySlug))
                {
                    if (!slugToId.TryGetValue(row.CategorySlug, out var resolved))
                    {
                        summary.Failed++;
                        summary.Errors.Add($"Product '{row.NameEn}': category '{row.CategorySlug}' could not be resolved.");
                        continue;
                    }

                    categoryId = resolved;
                }

                var additional = row.AdditionalCategorySlugs.Where(slugToId.ContainsKey).Select(slug => slugToId[slug]).ToList();
                var collections = (row.CollectionNames ?? []).Where(collectionNameToId.ContainsKey).Select(name => collectionNameToId[name]).ToList();
                if (planRow.ExistingId is { } existingId && planRow.Status != CatalogImportRowStatus.New)
                {
                    UpdateProduct(loaded[existingId], row, categoryId, additional, collections);
                    summary.Updated++;
                    continue;
                }

                var product = Product.Create(
                    row.NameAr ?? row.NameEn, row.NameEn, row.DescriptionAr ?? string.Empty, row.DescriptionEn ?? string.Empty,
                    row.Price ?? 0m, categoryId!.Value);
                product.SetInitialStock(row.StockQuantity ?? 0);
                product.SetAdditionalDescription(row.AdditionalDescriptionEn, row.AdditionalDescriptionAr);
                product.SetParentSku(planRow.ExistingId is not null && row.ParentSku is { } copied ? MakeUnique(copied, takenParentSkus) : row.ParentSku);
                product.SetSortOrder(row.SortOrder ?? 0);
                product.SetParentProduct(row.IsParent);
                product.SetAdditionalCategories(additional.Where(id => id != categoryId));
                product.SetCollections(collections);
                ApplyRequestedStatus(product, row.Status);
                catalogDb.Products.Add(product);
                MapProduct(row, product.Id);
                summary.Created++;
            }

            await catalogDb.SaveChangesAsync(cancellationToken);
        }

        void MapProduct(ParsedProductRow row, Guid id)
        {
            foreach (var key in new[] { row.ImportKey, row.ParentSku }.Where(k => !string.IsNullOrWhiteSpace(k)))
            {
                productKeyToId[key!] = id;
            }
        }

        job.ReportProgress(50);
        await context.ReportProgressAsync(50, cancellationToken);

        // ---------- Option groups, options and variants ----------
        if (options.IncludeVariants)
        {
            var catalogOptions = await ImportOptionBook.LoadAsync(catalogDb, cancellationToken);
            ApplyOptionGroups(plan, ProductId, catalogOptions, summary);
            await catalogDb.SaveChangesAsync(cancellationToken);

            job.ReportProgress(60);
            await context.ReportProgressAsync(60, cancellationToken);
            await ApplyVariantsAsync(plan.Variants, skuStrategy, job.CreatedBy, ProductId, catalogOptions, skuToVariantId, takenSkus, slugToId, collectionNameToId, summary, cancellationToken);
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
                    // A digital code's value is its identity: the same code can't be stocked twice, whatever the strategy.
                    summary.Skipped++;
                    continue;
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
                    || ProductId(row.ProductImportKey) is not { } productId)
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

            operation.Pending.AddRange(await CatalogChangeCapture.CollectAsync((DbContext)suppliersDb, catalogDb, cancellationToken));
            await suppliersDb.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>Applies a client-layout category row's status and descriptions. A row from an older layout (no status) leaves the state alone.</summary>
    private static void ApplyCategoryState(Category category, ParsedCategoryRow row)
    {
        if (row.DescriptionEn is not null)
        {
            category.SetDescription(CatalogImportText.ToHtml(row.DescriptionEn));
        }

        if (row.DescriptionAr is not null)
        {
            category.SetDescriptionAr(row.DescriptionAr);
        }

        if (row.SortOrder is { } sortOrder)
        {
            category.SetSortOrder(sortOrder);
        }

        if (CatalogImportText.Names(row.ClearFields, "DescriptionEN"))
        {
            category.SetDescription(null);
        }

        if (CatalogImportText.Names(row.ClearFields, "DescriptionAR"))
        {
            category.SetDescriptionAr(null);
        }

        if (CatalogImportMatcher.CategoryStatus(row) is not { } status)
        {
            return;
        }

        if (status.Equals("Draft", StringComparison.OrdinalIgnoreCase))
        {
            category.SetDraft(true);
        }
        else if (status.Equals("Inactive", StringComparison.OrdinalIgnoreCase))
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

    private static void FailInvalid<TRow>(IEnumerable<CatalogImportPlanRow<TRow>> rows, Func<TRow, string> label, ImportRunSummary summary)
    {
        foreach (var row in rows.Where(r => r.Status == CatalogImportRowStatus.Invalid))
        {
            summary.Failed++;
            summary.Errors.Add($"{label(row.Row)}: {string.Join(' ', row.Errors)}");
        }
    }

    private void UpdateProduct(Product product, ParsedProductRow row, Guid? categoryId, List<Guid> additional, List<Guid> collections)
    {
        product.Update(
            row.NameAr ?? product.NameAr,
            string.IsNullOrWhiteSpace(row.NameEn) ? product.NameEn : row.NameEn,
            row.DescriptionAr ?? product.DescriptionAr,
            row.DescriptionEn ?? product.DescriptionEn);
        if (row.Price is { } price)
        {
            product.ChangePrice(price);
        }

        if (row.AdditionalDescriptionEn is not null || row.AdditionalDescriptionAr is not null)
        {
            product.SetAdditionalDescription(
                row.AdditionalDescriptionEn ?? product.AdditionalDescriptionEn, row.AdditionalDescriptionAr ?? product.AdditionalDescriptionAr);
        }

        if (CatalogImportText.Names(row.ClearFields, "Description"))
        {
            product.Update(product.NameAr, product.NameEn, string.Empty, string.Empty);
        }

        if (CatalogImportText.Names(row.ClearFields, "AdditionalDescription"))
        {
            product.SetAdditionalDescription(null, null);
        }

        // Links added to a product that is already tracked must be handed to the context themselves (see SetAdditionalCategories):
        // left to the navigation alone they are saved as edits of rows that do not exist, and the whole import fails.
        var wanted = additional.Count > 0 ? additional
            : CatalogImportText.Names(row.ClearFields, "AdditionalCategories") ? []
            : product.AdditionalCategories.Select(c => c.CategoryId).ToList();
        if (categoryId is { } primary && primary != product.CategoryId)
        {
            catalogDb.ProductCategories.AddRange(product.SetAdditionalCategories(wanted.Where(id => id != primary && id != product.CategoryId)));
            product.ChangeCategory(primary);
        }

        catalogDb.ProductCategories.AddRange(product.SetAdditionalCategories(wanted.Where(id => id != product.CategoryId)));
        if (collections.Count > 0 || CatalogImportText.Names(row.ClearFields, "InternalCategories"))
        {
            catalogDb.ProductCollectionItems.AddRange(product.SetCollections(collections));
        }

        if (row.SortOrder is { } sortOrder)
        {
            product.SetSortOrder(sortOrder);
        }

        ApplyRequestedStatus(product, row.Status);
    }

    private void ApplyOptionGroups(CatalogImportPlan plan, Func<string, Guid?> productId, ImportOptionBook book, ImportRunSummary summary)
    {
        FailInvalid(plan.OptionGroups, r => $"Variant group '{r.Key}'", summary);
        FailInvalid(plan.Options, r => $"Variant option '{r.Value}'", summary);

        // A conditional group needs the option that reveals it, and an option needs its group, so the two are taken in turns
        // until neither moves any more.
        var groups = plan.OptionGroups.Where(r => r.Status is not (CatalogImportRowStatus.Invalid or CatalogImportRowStatus.Skip)).ToList();
        var values = plan.Options.Where(r => r.Status is not (CatalogImportRowStatus.Invalid or CatalogImportRowStatus.Skip)).ToList();
        int before;
        do
        {
            before = groups.Count + values.Count;
            groups.RemoveAll(planRow =>
            {
                var row = planRow.Row;
                if (productId(row.ProductImportKey) is not { } product)
                {
                    return false;
                }

                if (planRow.ExistingId is { } existingId && book.Group(existingId) is { } existing && existing.ProductId == product)
                {
                    if (planRow.Status == CatalogImportRowStatus.Updated)
                    {
                        catalogDb.Attach(existing);
                        existing.Update(
                            string.IsNullOrWhiteSpace(row.DisplayName) ? existing.DisplayName : row.DisplayName,
                            row.SortOrder ?? existing.SortOrder, row.IsRequired, existing.DescriptionHtml, row.DisplayNameAr);
                        summary.Updated++;
                    }

                    return true;
                }

                Guid? parentOption = null;
                if (!string.IsNullOrWhiteSpace(row.ParentKey))
                {
                    parentOption = CatalogImportMatcher.ParsePair(row.ParentKey) is { } parent ? book.FindOption(product, parent.Group, parent.Value) : null;
                    if (parentOption is null)
                    {
                        return false;
                    }
                }

                if (book.FindGroup(product, row.Key, parentOption) is null)
                {
                    var name = string.IsNullOrWhiteSpace(row.DisplayName) ? row.Key : row.DisplayName;
                    var group = ProductOptionGroup.Create(
                        product, row.Key, name, row.SortOrder ?? book.NextGroupOrder(product), row.IsRequired, parentOption, row.DisplayNameAr);
                    catalogDb.ProductOptionGroups.Add(group);
                    book.Add(group);
                    summary.Created++;
                    summary.NewVariantGroups.Add($"{name} ({row.Key})");
                }

                return true;
            });

            values.RemoveAll(planRow =>
            {
                var row = planRow.Row;
                if (productId(row.ProductImportKey) is not { } product || book.Groups(product, row.GroupKey) is not { Count: > 0 } named)
                {
                    return false;
                }

                if (planRow.ExistingId is { } existingId && planRow.Status == CatalogImportRowStatus.Updated
                    && book.Option(existingId) is { } existing && named.Any(g => g.Id == existing.OptionGroupId))
                {
                    catalogDb.Attach(existing);
                    existing.Update(string.IsNullOrWhiteSpace(row.Label) ? existing.Label : row.Label, row.SortOrder ?? existing.SortOrder, existing.DescriptionHtml, row.LabelAr);
                    summary.Updated++;
                    return true;
                }

                // Several conditional groups may share this name; which one gets a new value is then decided by the variant that uses it.
                if (named.Count == 1 && book.OptionIn(named[0].Id, row.Value) is null)
                {
                    AddOption(named[0].Id, row.Value, row.Label, row.IsDerived ? null : row.SortOrder, row.LabelAr, book, summary);
                }

                return true;
            });
        }
        while (groups.Count + values.Count < before);

        foreach (var stuck in groups)
        {
            summary.Failed++;
            summary.Errors.Add($"Variant group '{stuck.Row.Key}': product or parent group could not be resolved.");
        }

        foreach (var stuck in values)
        {
            summary.Failed++;
            summary.Errors.Add($"Variant option '{stuck.Row.Value}': variant group '{stuck.Row.GroupKey}' could not be resolved.");
        }
    }

    private Guid AddOption(Guid groupId, string value, string? label, int? sortOrder, string? labelAr, ImportOptionBook book, ImportRunSummary summary)
    {
        var option = ProductOption.Create(groupId, value, string.IsNullOrWhiteSpace(label) ? value : label, sortOrder ?? book.NextOptionOrder(groupId), null, labelAr);
        catalogDb.ProductOptions.Add(option);
        book.Add(option);
        summary.Created++;
        return option.Id;
    }

    private async Task ApplyVariantsAsync(
        IReadOnlyList<CatalogImportPlanRow<ParsedVariantRow>> rows,
        CatalogSkuStrategy skuStrategy,
        string? performedBy,
        Func<string, Guid?> productId,
        ImportOptionBook book,
        Dictionary<string, Guid> skuToVariantId,
        HashSet<string> takenSkus,
        IReadOnlyDictionary<string, Guid> categories,
        IReadOnlyDictionary<string, Guid> collections,
        ImportRunSummary summary,
        CancellationToken cancellationToken)
    {
        (await catalogDb.ProductVariants.AsNoTracking().Select(v => new { v.Id, v.Sku }).ToListAsync(cancellationToken))
            .ForEach(v => { skuToVariantId[v.Sku] = v.Id; takenSkus.Add(v.Sku); });
        FailInvalid(rows, r => $"Variant '{r.Sku ?? $"row {r.RowNumber}"}'", summary);

        static bool Writes(CatalogImportRowStatus status) =>
            status is CatalogImportRowStatus.Updated or CatalogImportRowStatus.Move or CatalogImportRowStatus.Replace;

        var updating = rows.Where(r => Writes(r.Status) && r.ExistingId is not null).Select(r => r.ExistingId!.Value).ToList();
        var loaded = await catalogDb.ProductVariants.AsSplitQuery().Include(v => v.SelectedOptions).Include(v => v.Categories).Include(v => v.Collections).Where(v => updating.Contains(v.Id)).ToDictionaryAsync(v => v.Id, cancellationToken);
        var oldParents = loaded.Values.Select(v => v.ProductId).Distinct().ToList();
        var basePrices = await catalogDb.Products.IgnoreQueryFilters().AsNoTracking()
            .Where(p => oldParents.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Price, cancellationToken);

        foreach (var planRow in rows.Where(r => r.Status != CatalogImportRowStatus.Invalid))
        {
            var row = planRow.Row;
            var label = row.Sku ?? $"row {row.RowNumber}";
            if (planRow.Status is CatalogImportRowStatus.Skip or CatalogImportRowStatus.Duplicate)
            {
                summary.Skipped++;
                continue;
            }

            if (productId(row.ProductImportKey) is not { } product)
            {
                summary.Failed++;
                summary.Errors.Add($"Variant '{label}': product '{row.ProductImportKey}' could not be resolved.");
                continue;
            }

            if (Writes(planRow.Status))
            {
                var variant = loaded[planRow.ExistingId!.Value];
                var before = variant.SelectedOptions.Select(o => o.OptionId).ToList();
                var moving = variant.ProductId != product;
                var failedBefore = summary.Failed;
                var picked = Pick(product, row, book, summary);
                if (summary.Failed > failedBefore)
                {
                    continue; // never save a variant with only some of its options
                }

                if (moving)
                {
                    // Without options of its own the variant keeps its choices, matched by name in the new parent's groups.
                    if (picked.Count == 0)
                    {
                        picked = PickPairs(product, book.PairsOf(before).Where(p => book.Groups(product, p.Group).Count > 0), book, summary);
                    }

                    if (summary.Failed > failedBefore)
                    {
                        continue;
                    }

                    summary.Moves.Add(new VariantMove(variant.Id, variant.ProductId, product));
                    catalogDb.InventoryAuditLogs.Add(InventoryAuditLog.Create(
                        InventoryAuditAction.VariantUpdated, productId: product, variantId: variant.Id, performedByUserId: performedBy,
                        details: $"Moved from product {variant.ProductId} by import"));
                    variant.MoveToProduct(product, row.PriceOverride ?? basePrices.GetValueOrDefault(variant.ProductId), row.SortOrder ?? variant.SortOrder);
                    variant.SetOptions(picked);
                    summary.Moved++;
                }
                else if (row.ReplaceOptions || row.Operation == CatalogImportOperation.Replace || CatalogImportText.Names(row.ClearFields, "VariantOptions"))
                {
                    variant.SetOptions(picked);
                    if (planRow.Status == CatalogImportRowStatus.Replace)
                    {
                        summary.Replaced++;
                    }
                }
                else if (picked.Count > 0)
                {
                    // Only the groups the sheet names change; the variant's other choices stay.
                    var named = book.PairsOf(picked).Select(p => p.Group).ToHashSet();
                    variant.SetOptions(before.Where(id => !book.PairsOf([id]).Any(p => named.Contains(p.Group))).Concat(picked));
                }

                variant.Update(
                    variant.Sku, variant.PlanId, row.PriceOverride ?? variant.PriceOverride, row.ComparePrice ?? variant.ComparePrice,
                    row.SortOrder ?? variant.SortOrder, variant.Status, variant.IsVisible, variant.MembershipPlanId,
                    row.LowStockThreshold ?? variant.LowStockThreshold, variant.CostPrice, variant.MemberPrice);
                if (CatalogImportMatcher.ClearsOptionText(row, variant.DescriptionEn ?? variant.DescriptionAr))
                {
                    variant.SetDescription(null, false);
                }
                else if (row.Description is not null && !CatalogImportText.SameHtml(variant.DescriptionHtml, row.Description))
                {
                    variant.SetDescription(CatalogImportText.ToHtml(row.Description), variant.ShowDescriptionInline);
                }

                ApplyContent(variant, row, categories, collections);
                ApplyRequestedVariantStatus(variant, row.Status);
                if (planRow.Status == CatalogImportRowStatus.Updated)
                {
                    summary.Updated++;
                }

                continue;
            }

            var failedCount = summary.Failed;
            var pickedOptions = Pick(product, row, book, summary);
            if (summary.Failed > failedCount)
            {
                continue;
            }


            // Sku strategy: UseImportedSku/GenerateMissingOnly-with-a-value keep the file's Sku (made unique when it is a copy of
            // an existing one); otherwise a fresh one is generated via the same helper the manual "Generate Variants" action uses.
            var providesOwnSku = !string.IsNullOrWhiteSpace(row.Sku) && skuStrategy != CatalogSkuStrategy.AutoGenerate;
            var sku = providesOwnSku
                ? (planRow.ExistingId is not null ? MakeUnique(row.Sku!, takenSkus) : row.Sku!)
                : VariantCombinationHelper.BuildSku(product.ToString("N")[..8].ToUpperInvariant(), book.PairsOf(pickedOptions).Select(p => p.Value).ToList(), takenSkus);
            takenSkus.Add(sku);

            var created = ProductVariant.Create(product, sku, null, row.PriceOverride, row.ComparePrice, row.SortOrder ?? 0, row.LowStockThreshold ?? 5);
            created.SetOptions(pickedOptions);
            if (row.Description is not null)
            {
                created.SetDescription(CatalogImportText.ToHtml(row.Description), false);
            }

            ApplyContent(created, row, categories, collections);
            ApplyRequestedVariantStatus(created, row.Status);
            catalogDb.ProductVariants.Add(created);
            if (!string.IsNullOrWhiteSpace(row.Sku))
            {
                skuToVariantId[row.Sku] = created.Id;
            }

            summary.Created++;
        }
    }

    /// <summary>The plan has already dropped every value that changes nothing, so what is left is set.</summary>
    private static void ApplyContent(ProductVariant variant, ParsedVariantRow row, IReadOnlyDictionary<string, Guid> categories, IReadOnlyDictionary<string, Guid> collections)
    {
        bool Clears(string field) => CatalogImportText.Names(row.ClearFields, field);
        if (Clears("Name"))
        {
            variant.SetNames(null, null);
        }

        if (Clears("Description"))
        {
            variant.SetDescriptions(null, null);
        }

        if (Clears("AdditionalDescription"))
        {
            variant.SetAdditionalDescriptionAr(null);
        }

        if (Clears("PrimaryCategory"))
        {
            variant.SetCategory(null);
        }

        if (Clears("AdditionalCategories"))
        {
            variant.SetCategories(null);
        }

        if (Clears("InternalCategories"))
        {
            variant.SetCollections(null);
        }

        if (Clears("MainImageRef"))
        {
            variant.SetImage(null);
        }

        if (row.Content is not { } content)
        {
            return;
        }

        variant.SetNames(content.NameEn ?? variant.NameEn, content.NameAr ?? variant.NameAr);
        variant.SetDescriptions(content.DescriptionEn ?? variant.DescriptionEn, content.DescriptionAr ?? variant.DescriptionAr);
        if (content.AdditionalDescriptionAr is { } text)
        {
            variant.SetAdditionalDescriptionAr(CatalogImportText.ToHtml(text));
        }

        if (content.CategorySlug is { } category)
        {
            variant.SetCategory(categories[category]);
        }

        if (content.AdditionalCategorySlugs is { } additional)
        {
            variant.SetCategories(additional.Select(slug => categories[slug]));
        }

        if (content.CollectionNames is { } names)
        {
            variant.SetCollections(names.Select(name => collections[name]));
        }

        if (content.ImageUrl is { } picture)
        {
            variant.SetImage(picture);
        }
    }

    private List<Guid> Pick(Guid product, ParsedVariantRow row, ImportOptionBook book, ImportRunSummary summary) =>
        PickPairs(
            product,
            row.SelectedOptionPairs is { Count: > 0 } pairs
                ? pairs.Select(p => (p.Key, p.Value))
                : row.SelectedOptionValues.SelectMany(value => book.PairsWithValue(product, value)),
            book, summary);

    /// <summary>The options for a set of choices. A choice in a conditional group is looked up under the option that was picked to reveal it.</summary>
    private List<Guid> PickPairs(Guid product, IEnumerable<(string Group, string Value)> pairs, ImportOptionBook book, ImportRunSummary summary)
    {
        var picked = new List<Guid>();
        var waiting = pairs.ToList();
        int before;
        do
        {
            before = waiting.Count;
            waiting.RemoveAll(pair =>
            {
                var group = book.Groups(product, pair.Group).FirstOrDefault(g => g.ParentOptionId is null || picked.Contains(g.ParentOptionId.Value));
                if (group is null)
                {
                    return false;
                }

                picked.Add(book.OptionIn(group.Id, pair.Value)?.Id ?? AddOption(group.Id, pair.Value, pair.Value, null, null, book, summary));
                return true;
            });
        }
        while (waiting.Count < before);

        foreach (var (group, value) in waiting)
        {
            summary.Failed++;
            summary.Errors.Add($"Variant option '{group}={value}': the option that reveals '{group}' is not chosen.");
        }

        return picked;
    }

    private static void ApplyRequestedVariantStatus(ProductVariant variant, string? statusText)
    {
        if (!Enum.TryParse<ProductVariantStatus>(statusText, ignoreCase: true, out var status) || variant.Status == status)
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

    /// <summary>
    /// Applies the sheet's Status through the product's own lifecycle methods. The plan has already refused what is not allowed
    /// and dropped a new product's request to go live, so a product only becomes Active here when it exists and can be sold.
    /// </summary>
    private static void ApplyRequestedStatus(Product product, string? statusText)
    {
        if (!Enum.TryParse<ProductStatus>(statusText, ignoreCase: true, out var desired) || product.Status == desired)
        {
            return;
        }

        switch (desired)
        {
            case ProductStatus.Active:
                product.Activate();
                break;
            case ProductStatus.Inactive:
                product.Deactivate();
                break;
            case ProductStatus.Archived:
                product.Archive();
                break;
            case ProductStatus.Draft:
                product.Unarchive();
                break;
        }
    }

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
        public List<VariantMove> Moves { get; } = [];
    }
}
