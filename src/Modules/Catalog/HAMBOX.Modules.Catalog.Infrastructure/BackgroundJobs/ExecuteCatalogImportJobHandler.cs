using System.Globalization;
using System.Net;
using System.Text.Json;
using HAMBOX.Application.Abstractions;
using HAMBOX.Application.BackgroundJobs;
using HAMBOX.Application.Variants;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.Categories.CategoryFilters;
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
using HAMBOX.Modules.Suppliers.Application.Abstractions;
using HAMBOX.Modules.Suppliers.Domain.Suppliers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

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
    ICatalogExchangeRates exchangeRates,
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

        // Only the words follow the admin: numbers and dates stay the server's. (Set in an async method, so it ends with it.)
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(payload.Language ?? "en");
        var summary = new ImportRunSummary();
        string? resultKey = null;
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
                package, catalogDb, payload.SkuStrategy, payload.Mode, payload.Strategy, payload.Corrections, payload.RowOverrides,
                payload.AllowCosts, exchangeRates, cancellationToken);
            if (payload.ExpectedFingerprint is { Length: > 0 } expected
                && CatalogImportMatcher.ToReport(job.Id, job.Format, job.EntityType, plan).Fingerprint != expected)
            {
                throw new CatalogImportBlockedException(
                    Say("The catalog changed after this file was checked, so nothing was imported. Check the file again to see what it would do now.", "تغيّر الكتالوج بعد فحص هذا الملف، لذلك لم يتم استيراد أي شيء. افحص الملف مرة أخرى لترى ما سيفعله الآن."));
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
                // Half a filter list would show customers something nobody asked for, so that sheet is always all or nothing.
                if (summary.Failed > 0 && (!payload.AllowPartial || job.EntityType == CatalogImportEntityType.FilterLists))
                {
                    throw new CatalogImportBlockedException(
                        Say($"{summary.Failed} row{(summary.Failed == 1 ? " has" : "s have")} errors, so nothing was imported. Fix them, or approve importing only the valid rows. ", $"عدد الصفوف التي بها أخطاء: {summary.Failed}، لذلك لم يتم استيراد أي شيء. صحّحها، أو وافق على استيراد الصفوف السليمة فقط. ")
                        + string.Join(" ", summary.Errors.Take(5)));
                }

                await MoveLinkedRecordsAsync(summary.Moves, ct);

                // Saved in the same transaction: the job is marked done exactly when its changes are.
                resultKey = await SaveRowsAsync(summary.Rows(plan), ct);
                job.MarkCompleted(resultKey, resultKey is null ? null : $"{Path.GetFileNameWithoutExtension(job.FileName)}-result.xlsx", JsonSerializer.Serialize(new CatalogPackageSummary(
                    summary.Created, summary.Updated, summary.Skipped, summary.Failed, summary.Errors, summary.NewVariantGroups,
                    summary.Moved, summary.Replaced, summary.Removed)));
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
            if (resultKey is not null)
            {
                await DropRowsAsync(resultKey); // it tells of changes that were taken back
            }

            var failedJob = await catalogDb.CatalogPackageJobs.FirstAsync(j => j.Id == payload.PackageJobId, CancellationToken.None);
            failedJob.MarkFailed(CatalogImportFailure.Describe(ex));
            await catalogDb.SaveChangesAsync(CancellationToken.None);
            if (ex is not CatalogImportBlockedException)
            {
                throw;
            }
        }
    }

    /// <summary>The rows' outcomes, for the result screen and its download. The import is what matters: it goes on without them if they can't be stored.</summary>
    private async Task<string?> SaveRowsAsync(IReadOnlyList<CatalogImportRowOutcome> rows, CancellationToken cancellationToken)
    {
        try
        {
            using var file = CatalogImportResults.Write(rows);
            return (await fileStorage.SaveAsync(file, "import-result.zip", CatalogImportResults.ContentType, CatalogImportResults.Folder, cancellationToken)).StorageKey;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The row results of an import could not be stored");
            return null;
        }
    }

    private async Task DropRowsAsync(string storageKey)
    {
        try
        {
            await fileStorage.DeleteAsync(storageKey, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The row results of a failed import could not be removed");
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
        var collectionTokenToId = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var productKeyToId = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var skuToVariantId = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var takenSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var takenSkus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // ---------- Categories (parents before children — iterative pass) ----------
        if (options.IncludeCategories)
        {
            (await catalogDb.Categories.AsNoTracking().Select(c => new { c.Id, c.Slug }).ToListAsync(cancellationToken))
                .ForEach(c => { slugToId[c.Slug] = c.Id; takenSlugs.Add(c.Slug); });

            FailInvalid(plan.Categories, r => Say($"Category '{r.Slug}'", $"الفئة «{r.Slug}»"), summary);
            var remaining = new List<CatalogImportPlanRow<ParsedCategoryRow>>(plan.Categories.Where(r => r.Status != CatalogImportRowStatus.Invalid));
            var placed = new List<Category>();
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
                            summary.Left(planRow, row.Slug);
                        }
                        else
                        {
                            var existing = await catalogDb.Categories.FirstAsync(c => c.Id == existingId, cancellationToken);
                            // A blank cell keeps what is there: the Arabic name, the parent (unless cleared by name) and so on.
                            var oldParent = existing.ParentId;
                            var newParent = parentId ?? (CatalogImportText.Names(row.ClearFields, "ParentCategoryKey", "ParentSlug") ? null : existing.ParentId);
                            existing.Update(row.NameAr ?? existing.NameAr, string.IsNullOrWhiteSpace(row.NameEn) ? existing.NameEn : row.NameEn, existing.Slug, newParent);
                            ApplyCategoryState(existing, row);
                            if (row.FilterList is { } filters && planRow.Changes?.Any(c => c.Field == "FilterGroups") == true)
                            {
                                await SaveFilterListAsync(existingId, filters, job.CreatedBy, cancellationToken);
                            }

                            if (existing.ParentId != oldParent)
                            {
                                placed.Add(existing);
                            }

                            summary.Updated++;
                            summary.Set(planRow, CatalogImportOutcome.Updated, existing.Slug);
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
                        if (row.FilterList is { } filters)
                        {
                            await SaveFilterListAsync(category.Id, filters, job.CreatedBy, cancellationToken);
                        }

                        placed.Add(category);

                        slugToId[row.Slug] = category.Id;
                        slugToId[slug] = category.Id;
                        takenSlugs.Add(slug);
                        summary.Created++;
                        summary.Set(planRow, CatalogImportOutcome.Created, slug);
                    }

                    remaining.Remove(planRow);
                    progressed = true;
                }
            }

            foreach (var stuck in remaining)
            {
                summary.Failed++;
                summary.Errors.Add(Say($"Category '{stuck.Row.Slug}': parent category could not be resolved.", $"الفئة «{stuck.Row.Slug}»: تعذّر تحديد الفئة الأم."));
                summary.FailedSince(stuck, summary.Errors.Count - 1);
            }

            await catalogDb.SaveChangesAsync(cancellationToken);

            // A category without a picture shows its parent's, so one that is new or has moved takes the picture of where it now is.
            // The ones under another placed category get theirs with it.
            var placedIds = placed.Select(c => c.Id).ToHashSet();
            foreach (var category in placed.Where(c => c.ParentId is not { } parent || !placedIds.Contains(parent)))
            {
                await CategoryImageResolution.ApplyAndPropagateAsync(catalogDb, category, cancellationToken);
                await catalogDb.SaveChangesAsync(cancellationToken);
            }
        }

        // ---------- Internal categories (collections), parents before children. The plan has settled which one every name means. ----------
        if (options.IncludeCollections)
        {
            var stored = new InternalCategoryIndex((await catalogDb.ProductCollections.AsNoTracking().Select(c => new { c.Id, c.Name, c.ParentId }).ToListAsync(cancellationToken))
                .Select(c => (c.Id, c.Name, c.ParentId)));
            foreach (var id in stored.Ids)
            {
                collectionTokenToId[stored.Ref(id)] = id;
            }

            FailInvalid(plan.Collections, r => Say($"Internal category '{r.Name}'", $"الفئة الداخلية «{r.Name}»"), summary);
            var remainingCollections = plan.Collections.Where(r => r.Status != CatalogImportRowStatus.Invalid).ToList();
            var progressedCollections = true;
            while (remainingCollections.Count > 0 && progressedCollections)
            {
                progressedCollections = false;
                foreach (var planRow in remainingCollections.ToList())
                {
                    var row = planRow.Row;
                    if (row.ParentToken is not null && !collectionTokenToId.ContainsKey(row.ParentToken))
                    {
                        continue; // parent not created yet — retry next pass
                    }

                    Guid? parentId = row.ParentToken is null ? null : collectionTokenToId[row.ParentToken];
                    if (planRow.ExistingId is { } existingId && planRow.Status != CatalogImportRowStatus.New)
                    {
                        if (planRow.Status is CatalogImportRowStatus.Skip or CatalogImportRowStatus.Duplicate)
                        {
                            summary.Skipped++;
                            summary.Left(planRow, row.Name);
                        }
                        else
                        {
                            var existing = await catalogDb.ProductCollections.FirstAsync(c => c.Id == existingId, cancellationToken);
                            string? Kept(string? value, string? current, params string[] names) =>
                                value ?? (CatalogImportText.Names(row.ClearFields, names) ? null : current);
                            existing.Update(
                                row.Name, Kept(row.Description, existing.Description, "Description", "DescriptionEN"), Kept(row.Color, existing.Color, "Color"),
                                Kept(row.Icon, existing.Icon, "Icon"), parentId, row.SortOrder ?? existing.SortOrder);
                            summary.Updated++;
                            summary.Set(planRow, CatalogImportOutcome.Updated, existing.Name);
                        }
                    }
                    else
                    {
                        var collection = ProductCollection.Create(row.Name, row.Description, row.Color, row.Icon, parentId, row.SortOrder ?? 0);
                        catalogDb.ProductCollections.Add(collection);
                        collectionTokenToId[row.Token!] = collection.Id;
                        summary.Created++;
                        summary.Set(planRow, CatalogImportOutcome.Created, collection.Name);
                    }

                    remainingCollections.Remove(planRow);
                    progressedCollections = true;
                }
            }

            foreach (var stuck in remainingCollections)
            {
                summary.Failed++;
                summary.Errors.Add(Say($"Internal category '{stuck.Row.Name}': its parent could not be resolved.", $"الفئة الداخلية «{stuck.Row.Name}»: تعذّر تحديد الفئة الأم."));
                summary.FailedSince(stuck, summary.Errors.Count - 1);
            }

            await catalogDb.SaveChangesAsync(cancellationToken);
        }

        job.ReportProgress(40);
        await context.ReportProgressAsync(40, cancellationToken);

        // ---------- Products (always processed — the base entity for both formats) ----------
        var productIndex = await catalogDb.Products.AsNoTracking().Select(p => new { p.Id, p.ParentSku }).ToListAsync(cancellationToken);
        var skuById = productIndex.ToDictionary(p => p.Id, p => p.ParentSku);
        var lookup = new CatalogProductLookup(productIndex.Select(p => (p.Id, p.ParentSku)));
        var takenParentSkus = productIndex.Select(p => p.ParentSku).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        Guid? ProductId(string reference) => productKeyToId.TryGetValue(reference, out var id) ? id : lookup.Find(reference);

        {
            FailInvalid(plan.Products, r => Say($"Product '{r.ParentSku ?? r.NameEn}'", $"المنتج «{r.ParentSku ?? r.NameEn}»"), summary);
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
                        summary.Left(planRow, skuById.GetValueOrDefault(knownId) ?? CatalogProductLookup.ShortCode(knownId), knownId);
                        continue;
                    }
                }

                Guid? categoryId = null;
                if (!string.IsNullOrWhiteSpace(row.CategorySlug))
                {
                    if (!slugToId.TryGetValue(row.CategorySlug, out var resolved))
                    {
                        summary.Failed++;
                        summary.Errors.Add(Say($"Product '{row.NameEn}': category '{row.CategorySlug}' could not be resolved.", $"المنتج «{row.NameEn}»: تعذّر تحديد الفئة «{row.CategorySlug}»."));
                        summary.FailedSince(planRow, summary.Errors.Count - 1);
                        continue;
                    }

                    categoryId = resolved;
                }

                var additional = row.AdditionalCategorySlugs.Where(slugToId.ContainsKey).Select(slug => slugToId[slug]).ToList();
                var collections = (row.CollectionNames ?? []).Where(collectionTokenToId.ContainsKey).Select(name => collectionTokenToId[name]).ToList();
                if (planRow.ExistingId is { } existingId && planRow.Status != CatalogImportRowStatus.New)
                {
                    UpdateProduct(loaded[existingId], row, categoryId, additional, collections);
                    summary.Updated++;
                    summary.Set(planRow, CatalogImportOutcome.Updated, loaded[existingId].ParentSku ?? CatalogProductLookup.ShortCode(existingId), existingId);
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
                ApplyLimits(product, row);
                ApplyRequestedStatus(product, row.Status);
                catalogDb.Products.Add(product);
                MapProduct(row, product.Id);
                summary.Created++;
                summary.Set(planRow, CatalogImportOutcome.Created, product.ParentSku ?? CatalogProductLookup.ShortCode(product.Id), product.Id);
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
            await ApplyVariantsAsync(plan.Variants, skuStrategy, job.CreatedBy, ProductId, catalogOptions, skuToVariantId, takenSkus, slugToId, collectionTokenToId, summary, cancellationToken);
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
                    summary.Set(planRow, CatalogImportOutcome.Failed, null, null, [.. planRow.Errors]);
                    summary.Errors.Add(Say($"Code for '{row.VariantSku}': {string.Join(' ', planRow.Errors)}", $"كود للخيار «{row.VariantSku}»: {string.Join(' ', planRow.Errors)}"));
                    continue;
                }

                if (planRow.Status == CatalogImportRowStatus.Duplicate)
                {
                    // A digital code's value is its identity: the same code can't be stocked twice, whatever the strategy.
                    summary.Skipped++;
                    summary.Left(planRow, row.VariantSku);
                    continue;
                }

                if (!skuToVariantId.TryGetValue(row.VariantSku, out var variantId))
                {
                    summary.Failed++;
                    summary.Errors.Add(Say($"Code for '{row.VariantSku}': variant could not be resolved.", $"كود للخيار «{row.VariantSku}»: تعذّر تحديد الخيار."));
                    summary.FailedSince(planRow, summary.Errors.Count - 1);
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
                summary.Set(planRow, CatalogImportOutcome.Created, row.VariantSku);
            }

            await catalogDb.SaveChangesAsync(cancellationToken);
        }

        job.ReportProgress(90);
        await context.ReportProgressAsync(90, cancellationToken);

        // ---------- Prices (the Pricing sheet) ----------
        await ApplyPricesAsync(plan.Prices ?? [], summary, cancellationToken);

        await ApplyFilterListsAsync(plan.FilterLists ?? FilterListPlan.Empty, summary, job.CreatedBy, cancellationToken);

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
                    summary.Errors.Add(Say($"Supplier mapping for '{row.ExternalProductId}': supplier or product not found — skipped.", $"ربط المورد «{row.ExternalProductId}»: المورد أو المنتج غير موجود، لذلك تم تخطيه."));
                    summary.Skipped++;
                    summary.Set(planRow, CatalogImportOutcome.Skipped, null, null, summary.Errors[^1]);
                    continue;
                }

                var mapping = SupplierProductMapping.Create(
                    supplierId, productId, row.ExternalProductId, row.ExternalSku, null, row.BuyingPrice, row.Currency, row.Priority);
                suppliersDb.SupplierProductMappings.Add(mapping);
                summary.Created++;
                summary.Set(planRow, CatalogImportOutcome.Created, row.ExternalProductId, productId);
            }

            operation.Pending.AddRange(await CatalogChangeCapture.CollectAsync((DbContext)suppliersDb, catalogDb, cancellationToken));
            await suppliersDb.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>Applies a client-layout category row's status and descriptions. A row from an older layout (no status) leaves the state alone.</summary>
    private static void ApplyCategoryState(Category category, ParsedCategoryRow row)
    {
        if (row.DescriptionEn is not null && !CatalogImportText.SameHtml(category.DescriptionHtml, row.DescriptionEn))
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

    /// <summary>Replaces a category's own filter list with the planned one; the list it had is kept as an earlier version that can be brought back.</summary>
    private async Task SaveFilterListAsync(Guid categoryId, IReadOnlyList<CategoryFilterInput> list, string? userId, CancellationToken cancellationToken)
    {
        var current = await catalogDb.CategoryFacetSettings.Where(s => s.CategoryId == categoryId).ToListAsync(cancellationToken);
        FilterListSnapshots.Record(catalogDb, categoryId, "Imported", current, userId);
        catalogDb.CategoryFacetSettings.RemoveRange(current);
        catalogDb.CategoryFacetSettings.AddRange(list.Select((f, order) => CategoryFacetSetting.Create(
            categoryId, f.GroupKey, f.DisplayNameEn, f.DisplayNameAr, order, f.IsVisible, f.DependsOnGroupKey, f.DependsOnValues, f.IsSearchable)));
    }

    private async Task ApplyFilterListsAsync(FilterListPlan plan, ImportRunSummary summary, string? userId, CancellationToken cancellationToken)
    {
        FailInvalid(plan.Rows, r => Say($"Row {r.RowNumber} ({r.Label})", $"صف {r.RowNumber} ({r.Label})"), summary);
        summary.Created += plan.Rows.Count(r => r.Status == CatalogImportRowStatus.New);
        summary.Updated += plan.Rows.Count(r => r.Status == CatalogImportRowStatus.Updated);
        summary.Removed += plan.Rows.Count(r => r.Status == CatalogImportRowStatus.Removed);
        summary.Skipped += plan.Rows.Count(r => r.Status == CatalogImportRowStatus.Duplicate);
        foreach (var row in plan.Rows.Where(r => r.Status != CatalogImportRowStatus.Invalid))
        {
            summary.Set(row, row.Status switch
            {
                CatalogImportRowStatus.New => CatalogImportOutcome.Created,
                CatalogImportRowStatus.Updated => CatalogImportOutcome.Updated,
                CatalogImportRowStatus.Removed => CatalogImportOutcome.Removed,
                _ => CatalogImportOutcome.Unchanged,
            }, row.Row.Label);
        }

        foreach (var change in plan.Lists)
        {
            await SaveFilterListAsync(change.CategoryId, change.List ?? [], userId, cancellationToken);
        }

        await catalogDb.SaveChangesAsync(cancellationToken);
    }

    private static void FailInvalid<TRow>(IEnumerable<CatalogImportPlanRow<TRow>> rows, Func<TRow, string> label, ImportRunSummary summary)
    {
        foreach (var row in rows.Where(r => r.Status == CatalogImportRowStatus.Invalid))
        {
            summary.Failed++;
            summary.Set(row, CatalogImportOutcome.Failed, null, null, [.. row.Errors]);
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

        ApplyLimits(product, row);
        ApplyRequestedStatus(product, row.Status);
    }

    private static void ApplyLimits(Product product, ParsedProductRow row)
    {
        if (row.NewLimits is { } limits)
        {
            product.SetPurchaseControls(limits.PerOrder, limits.PerUserPerDay, limits.RequiresManualReview, limits.ExemptMembers);
        }
    }

    private void ApplyOptionGroups(CatalogImportPlan plan, Func<string, Guid?> productId, ImportOptionBook book, ImportRunSummary summary)
    {
        FailInvalid(plan.OptionGroups, r => Say($"Variant group '{r.Key}'", $"مجموعة الخيارات «{r.Key}»"), summary);
        FailInvalid(plan.Options, r => Say($"Variant option '{r.Value}'", $"القيمة «{r.Value}»"), summary);

        void Settle(object planRow, CatalogImportRowStatus status, string name, Guid product) => summary.Set(
            planRow,
            status switch
            {
                CatalogImportRowStatus.New => CatalogImportOutcome.Created,
                CatalogImportRowStatus.Updated => CatalogImportOutcome.Updated,
                _ => CatalogImportOutcome.Unchanged,
            }, name, product);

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

                    Settle(planRow, planRow.Status, row.Key, product);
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

                Settle(planRow, planRow.Status, row.Key, product);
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
                    Settle(planRow, planRow.Status, row.Value, product);
                    return true;
                }

                // Several conditional groups may share this name; which one gets a new value is then decided by the variant that uses it.
                if (named.Count == 1 && book.OptionIn(named[0].Id, row.Value) is null)
                {
                    AddOption(named[0].Id, row.Value, row.Label, row.IsDerived ? null : row.SortOrder, row.LabelAr, book, summary);
                }

                Settle(planRow, planRow.Status, row.Value, product);
                return true;
            });
        }
        while (groups.Count + values.Count < before);

        foreach (var stuck in groups)
        {
            summary.Failed++;
            summary.Errors.Add(Say($"Variant group '{stuck.Row.Key}': product or parent group could not be resolved.", $"مجموعة الخيارات «{stuck.Row.Key}»: تعذّر تحديد المنتج أو المجموعة الأم."));
            summary.FailedSince(stuck, summary.Errors.Count - 1);
        }

        foreach (var stuck in values)
        {
            summary.Failed++;
            summary.Errors.Add(Say($"Variant option '{stuck.Row.Value}': variant group '{stuck.Row.GroupKey}' could not be resolved.", $"القيمة «{stuck.Row.Value}»: تعذّر تحديد مجموعة الخيارات «{stuck.Row.GroupKey}»."));
            summary.FailedSince(stuck, summary.Errors.Count - 1);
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
        FailInvalid(rows, r => Say($"Variant '{r.Sku ?? $"row {r.RowNumber}"}'", $"الخيار «{r.Sku ?? $"صف {r.RowNumber}"}»"), summary);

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
                summary.Left(planRow, row.Sku, productId(row.ProductImportKey));
                continue;
            }

            if (productId(row.ProductImportKey) is not { } product)
            {
                summary.Failed++;
                summary.Errors.Add(Say($"Variant '{label}': product '{row.ProductImportKey}' could not be resolved.", $"الخيار «{label}»: تعذّر تحديد المنتج «{row.ProductImportKey}»."));
                summary.FailedSince(planRow, summary.Errors.Count - 1);
                continue;
            }

            if (Writes(planRow.Status))
            {
                var variant = loaded[planRow.ExistingId!.Value];
                var before = variant.SelectedOptions.Select(o => o.OptionId).ToList();
                var moving = variant.ProductId != product;
                var (failedBefore, errorsBefore) = (summary.Failed, summary.Errors.Count);
                var picked = Pick(product, row, book, summary);
                if (summary.Failed > failedBefore)
                {
                    summary.FailedSince(planRow, errorsBefore);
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
                        summary.FailedSince(planRow, errorsBefore);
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
                summary.Set(planRow, planRow.Status switch
                {
                    CatalogImportRowStatus.Move => CatalogImportOutcome.Moved,
                    CatalogImportRowStatus.Replace => CatalogImportOutcome.Replaced,
                    _ => CatalogImportOutcome.Updated,
                }, variant.Sku, product);
                if (planRow.Status == CatalogImportRowStatus.Updated)
                {
                    summary.Updated++;
                }

                continue;
            }

            var (failedCount, errorCount) = (summary.Failed, summary.Errors.Count);
            var pickedOptions = Pick(product, row, book, summary);
            if (summary.Failed > failedCount)
            {
                summary.FailedSince(planRow, errorCount);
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
            summary.Set(planRow, CatalogImportOutcome.Created, created.Sku, product);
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

        if (Clears(ParsedLimits.Field))
        {
            variant.InheritLimits();
        }

        if (row.NewLimits is { } limits)
        {
            variant.SetLimits(limits.PerOrder, limits.PerUserPerDay, limits.RequiresManualReview, limits.ExemptMembers);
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
            summary.Errors.Add(Say($"Variant option '{group}={value}': the option that reveals '{group}' is not chosen.", $"القيمة «{group}={value}»: لم تُختر القيمة التي تُظهر «{group}»."));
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
        var result = await CatalogPriceApplier.ApplyAsync(catalogDb, prices, cancellationToken);
        summary.Updated += result.Updated;
        summary.Skipped += result.Skipped;
        summary.Failed += result.Errors.Count;
        summary.Errors.AddRange(result.Errors);
        foreach (var row in prices)
        {
            if (row.Status == CatalogImportRowStatus.Duplicate)
            {
                summary.Left(row, row.Row.Sku);
            }
            else if (result.Products.TryGetValue(row, out var product))
            {
                summary.Set(row, CatalogImportOutcome.Updated, row.Row.Sku, product);
            }
            else
            {
                summary.Set(row, CatalogImportOutcome.Failed, null, null, row.Errors.Count > 0 ? [.. row.Errors] : [Say("The variant was not found.", "الخيار غير موجود.")]);
            }
        }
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
        public int Removed { get; set; }
        public int Failed { get; set; }
        public List<string> Errors { get; } = [];
        public List<string> NewVariantGroups { get; } = [];
        public List<VariantMove> Moves { get; } = [];

        private readonly Dictionary<object, (CatalogImportOutcome Outcome, string? Reference, Guid? ProductId, string[] Messages)> _outcomes =
            new(ReferenceEqualityComparer.Instance);

        /// <summary>What was done for a row of the plan, noted where it was done.</summary>
        public void Set(object planRow, CatalogImportOutcome outcome, string? reference, Guid? productId = null, params string[] messages) =>
            _outcomes[planRow] = (outcome, reference, productId, messages);

        /// <summary>A row nothing was done for, because it changes nothing or because the admin chose to leave existing records alone.</summary>
        public void Left<TRow>(CatalogImportPlanRow<TRow> planRow, string? reference, Guid? productId = null) =>
            Set(planRow, planRow.Status == CatalogImportRowStatus.Skip ? CatalogImportOutcome.Skipped : CatalogImportOutcome.Unchanged, reference, productId);

        /// <summary>A row that turned out to be impossible, for the reasons added after <paramref name="errorsBefore"/>.</summary>
        public void FailedSince(object planRow, int errorsBefore) =>
            Set(planRow, CatalogImportOutcome.Failed, null, null, [.. Errors.Skip(errorsBefore)]);

        /// <summary>One line for every row of the file, and one for a group or value read out of a row when it failed. A row nobody came to belongs to a part this import left out.</summary>
        public List<CatalogImportRowOutcome> Rows(CatalogImportPlan plan) =>
            CatalogImportMatcher.Lines(plan).Select(l =>
            {
                var (outcome, reference, productId, messages) = _outcomes.TryGetValue(l.PlanRow, out var known) ? known : (CatalogImportOutcome.NotIncluded, null, null, []);
                return (l.Derived, Row: new CatalogImportRowOutcome(l.Result.RowNumber, l.Result.EntityType, l.Result.Label, outcome, reference, productId, messages));
            }).Where(l => !l.Derived || l.Row.Outcome == CatalogImportOutcome.Failed).Select(l => l.Row).ToList();
    }
}
