using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HAMBOX.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.BulkEdit;
using HAMBOX.Modules.Catalog.Application.Features.History;
using HAMBOX.Modules.Catalog.Application.Features.Products;
using HAMBOX.Modules.Catalog.Application.Services;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.History;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Catalog.Infrastructure.History;
using HAMBOX.Modules.Catalog.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Infrastructure.BulkEdit;

/// <summary>
/// Edits many products and variants at once. There is one code path: it loads the records, edits them with their own domain
/// methods, and reads what changed the way the history does. The preview then throws the edits away and a run saves them, so what
/// the admin was shown and what happens can't drift apart.
/// </summary>
internal sealed class CatalogBulkEditor(
    CatalogDbContext db, CatalogOperationContext operation, ICurrentUserPermissions permissions, IDateTimeProvider clock) : ICatalogBulkEditor
{
    public const int MaxRecords = 30_000;

    private const string ProductKind = nameof(Product);
    private const string VariantKind = nameof(ProductVariant);

    private sealed class Target
    {
        public required Product Product { get; init; }
        public ProductVariant? Variant { get; init; }
        public required string StatusBefore { get; init; }
        public BulkEditRowState? State { get; private set; }
        public List<BulkEditNote> Notes { get; } = [];
        public Guid Id => Variant?.Id ?? Product.Id;
        public bool Open => State is null;

        public void Note(string code, string text, params string[] args) => Notes.Add(new BulkEditNote(code, text, args));

        /// <summary>The status can't change. On its own that leaves the record out; next to other edits it is only worth knowing.</summary>
        public void Decline(bool only, string code, string text)
        {
            if (only)
            {
                Skip(code, text);
            }
            else
            {
                Note(code, text);
            }
        }

        public void Skip(string code, string text, params string[] args) => Close(BulkEditRowState.Skipped, code, text, args);

        /// <summary>None of its changes happen, not just the one that failed.</summary>
        public void Block(string code, string text, params string[] args) => Close(BulkEditRowState.Blocked, code, text, args);

        private void Close(BulkEditRowState state, string code, string text, string[] args)
        {
            if (Open)
            {
                State = state;
                Notes.Clear();
                Notes.Add(new BulkEditNote(code, text, args));
            }
        }
    }

    /// <summary>One attempt at the edit: everything it loaded and everything it did.</summary>
    private sealed class Work
    {
        public required Dictionary<Guid, Product> Products { get; init; }
        public required ILookup<Guid, ProductVariant> Variants { get; init; }
        public required List<Target> ProductTargets { get; init; }
        public required List<Target> VariantTargets { get; init; }
        public Dictionary<Guid, decimal> OldProductPrices { get; } = [];
        public ILookup<(Guid Product, Guid Filter), ProductFilterValue> FilterRows { get; set; } = null!;
        public Dictionary<string, FilterDefinition> Filters { get; } = [];
        public ILookup<Guid, ProductOptionGroup> OptionGroups { get; set; } = null!;
        public List<(ProductVariant Variant, FulfillmentMode Previous)> DeliveryChanges { get; } = [];
        public List<CatalogChange> Changes { get; set; } = [];
        public IEnumerable<Target> Targets => ProductTargets.Concat(VariantTargets);
    }

    public async Task<BulkEditPlan> PreviewAsync(BulkEditRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await DescribeAsync(request, await PlanAsync(request, cancellationToken), cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
            db.ChangeTracker.AutoDetectChangesEnabled = true;
        }
    }

    public async Task RunAsync(Guid runId, BulkEditRequest request, string expectedFingerprint, CancellationToken cancellationToken)
    {
        operation.Name = "BulkEdit";
        operation.Source = CatalogOperationSource.Bulk;
        operation.Header = null;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var (userId, userName) = await db.CatalogBulkEditRuns.AsNoTracking().Where(r => r.Id == runId)
                .Select(r => new ValueTuple<string?, string?>(r.RequestedBy, r.RequestedByName)).SingleAsync(cancellationToken);
            var work = await PlanAsync(request, cancellationToken);
            if (Fingerprint(work) != expectedFingerprint)
            {
                throw new BulkEditBlockedException(
                    "Stale", "The catalog changed after this edit was checked, so nothing was changed. Check it again to see what it would do now.");
            }

            var blocked = work.Targets.Where(t => t.State == BulkEditRowState.Blocked).ToList();
            if (blocked.Count > 0 && !request.SkipBlocked)
            {
                throw new BulkEditBlockedException("Blocked", $"{blocked.Count} records can't be changed, so nothing was. {blocked[0].Notes[0].Text}");
            }

            var plan = await DescribeAsync(request, work, cancellationToken);
            if (plan.ChangedCount + plan.DependentCount > 0)
            {
                foreach (var product in work.Changes.Where(c => c.RootType == ProductKind).Select(c => c.RootId).Distinct())
                {
                    work.Products[product].RecordAdminEdit(userId, userName);
                }

                Audit(work, userId);
                db.ChangeTracker.AutoDetectChangesEnabled = true;
                await db.SaveChangesAsync(cancellationToken);
            }

            // Finished in the same transaction as the edit: a job that is run again after a crash either finds it done or finds nothing done.
            db.ChangeTracker.Clear();
            db.ChangeTracker.AutoDetectChangesEnabled = true;
            var left = plan.Rows.Where(r => r.State is BulkEditRowState.Blocked or BulkEditRowState.Skipped).ToList();
            var run = await db.CatalogBulkEditRuns.SingleAsync(r => r.Id == runId, cancellationToken);
            run.Complete(
                plan.ChangedCount + plan.DependentCount, plan.UnchangedCount, left.Count, left.Count == 0 ? null : JsonSerializer.Serialize(left),
                operation.Header?.Id, clock.UtcNow);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new BulkEditBlockedException("Stale", "Someone changed one of these products at the same moment, so nothing was changed. Check it again.");
        }
    }

    // ---------- the plan ----------

    private async Task<Work> PlanAsync(BulkEditRequest request, CancellationToken cancellationToken)
    {
        if (BulkEditFields.Problem(request) is { } problem)
        {
            throw new BulkEditBlockedException("Invalid", problem);
        }

        var (productIds, variantIds) = await ResolveAsync(request, cancellationToken);
        var blocked = new Dictionary<Guid, BulkEditNote>();
        while (true)
        {
            // A blocked record must stay as it is, and leaving it alone can decide what its product or its variants may do. So the
            // edit starts over without it until no new record is blocked.
            db.ChangeTracker.Clear();
            db.ChangeTracker.AutoDetectChangesEnabled = false;
            var work = await LoadAsync(request, productIds, variantIds, cancellationToken);
            foreach (var target in work.Targets.Where(t => blocked.ContainsKey(t.Id)))
            {
                var note = blocked[target.Id];
                target.Block(note.Code, note.Text, [.. note.Args]);
            }

            await ApplyAsync(request, work, cancellationToken);
            var fresh = work.Targets.Where(t => t.State == BulkEditRowState.Blocked && !blocked.ContainsKey(t.Id)).ToList();
            if (fresh.Count == 0)
            {
                work.Changes = await CatalogChangeCapture.CollectAsync(db, db, cancellationToken);
                return work;
            }

            fresh.ForEach(t => blocked[t.Id] = t.Notes[0]);
        }
    }

    private async Task<(HashSet<Guid> Products, HashSet<Guid> Variants)> ResolveAsync(BulkEditRequest request, CancellationToken cancellationToken)
    {
        var selection = request.Selection;
        HashSet<Guid> products = [];
        HashSet<Guid> variants = request.Scope == BulkEditScope.Products ? [] : [.. selection.VariantIds ?? []];
        if (selection.SelectAllMatching || selection.ProductIds is { Count: > 0 })
        {
            var resolved = await BulkProductSelectionResolver.ResolveAsync(
                db,
                new BulkProductSelection(
                    selection.SelectAllMatching ? null : selection.ProductIds, selection.SearchTerm, selection.Status, selection.CategoryId,
                    selection.SelectAllMatching, selection.CollectionId),
                cancellationToken);
            if (resolved.IsFailure)
            {
                throw new BulkEditBlockedException("Invalid", resolved.Error.Description);
            }

            products = [.. resolved.Value];
        }

        if (request.Scope != BulkEditScope.Products)
        {
            foreach (var ids in products.Chunk(1000))
            {
                variants.UnionWith(await db.ProductVariants.Where(v => ids.Contains(v.ProductId) && !v.IsDeleted).Select(v => v.Id).ToListAsync(cancellationToken));
            }
        }

        if (request.Scope == BulkEditScope.Variants)
        {
            products = [];
        }

        return (products.Count + variants.Count) switch
        {
            0 => throw new BulkEditBlockedException("Empty", "Nothing is selected."),
            > MaxRecords => throw new BulkEditBlockedException("TooMany", $"Up to {MaxRecords:N0} records can be edited at once. Narrow the selection."),
            _ => (products, variants),
        };
    }

    private async Task<Work> LoadAsync(BulkEditRequest request, HashSet<Guid> productIds, HashSet<Guid> variantIds, CancellationToken cancellationToken)
    {
        var parents = new HashSet<Guid>(productIds);
        foreach (var ids in variantIds.Chunk(1000))
        {
            parents.UnionWith(await db.ProductVariants.Where(v => ids.Contains(v.Id) && !v.IsDeleted).Select(v => v.ProductId).ToListAsync(cancellationToken));
        }

        var fields = request.Changes.Select(c => c.Field).ToHashSet();
        var products = new Dictionary<Guid, Product>();
        var variants = new List<ProductVariant>();
        var groups = new List<ProductOptionGroup>();
        foreach (var ids in parents.Chunk(1000))
        {
            await HoldAsync(ids, cancellationToken);
            var query = db.Products.Where(p => ids.Contains(p.Id));
            if (fields.Contains(BulkEditFields.Category) || fields.Contains(BulkEditFields.AdditionalCategories))
            {
                query = query.Include(p => p.AdditionalCategories);
            }

            if (fields.Contains(BulkEditFields.InternalCategories))
            {
                query = query.Include(p => p.Collections);
            }

            foreach (var product in await query.AsTracking().ToListAsync(cancellationToken))
            {
                products[product.Id] = product;
            }

            var children = db.ProductVariants.AsTracking().AsSplitQuery().Where(v => ids.Contains(v.ProductId) && !v.IsDeleted);
            if (variantIds.Count > 0)
            {
                children = fields.Contains(BulkEditFields.AdditionalCategories) ? children.Include(v => v.Categories) : children;
                children = fields.Contains(BulkEditFields.InternalCategories) ? children.Include(v => v.Collections) : children;
                children = fields.Contains(BulkEditFields.Filter) ? children.Include(v => v.Filters).Include(v => v.FilterValues) : children;
                if (fields.Contains(BulkEditFields.Name))
                {
                    children = children.Include(v => v.SelectedOptions);
                    groups.AddRange(await db.ProductOptionGroups.AsNoTracking().Include(g => g.Options).Where(g => ids.Contains(g.ProductId)).ToListAsync(cancellationToken));
                }
            }

            variants.AddRange(await children.ToListAsync(cancellationToken));
        }

        var work = new Work
        {
            Products = products,
            Variants = variants.ToLookup(v => v.ProductId),
            OptionGroups = groups.ToLookup(g => g.ProductId),
            ProductTargets = products.Values.Where(p => productIds.Contains(p.Id)).OrderBy(p => p.NameEn, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Id)
                .Select(p => new Target { Product = p, StatusBefore = p.Status.ToString() }).ToList(),
            VariantTargets = variants.Where(v => variantIds.Contains(v.Id) && products.ContainsKey(v.ProductId))
                .OrderBy(v => products[v.ProductId].NameEn, StringComparer.OrdinalIgnoreCase).ThenBy(v => v.ProductId).ThenBy(v => v.SortOrder).ThenBy(v => v.Sku, StringComparer.Ordinal)
                .Select(v => new Target { Product = products[v.ProductId], Variant = v, StatusBefore = v.Status.ToString() }).ToList(),
        };
        foreach (var product in products.Values)
        {
            work.OldProductPrices[product.Id] = product.Price;
        }

        await LoadChoicesAsync(request, work, cancellationToken);
        return work;
    }

    /// <summary>
    /// During a run nobody else can change these records until it is saved, so what is compared with the preview is what gets
    /// edited. Customers can still read them. A preview holds nothing.
    /// </summary>
    private async Task HoldAsync(Guid[] productIds, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
        {
            return;
        }

        var ids = JsonSerializer.Serialize(productIds);

        // By the clustered key: a lock on another index would not stop a write to the row itself.
        await db.Database.SqlQuery<Guid>($"""
            SELECT Id AS Value FROM catalog.Products WITH (UPDLOCK, FORCESEEK(1(Id)))
            WHERE Id IN (SELECT CAST(value AS uniqueidentifier) FROM OPENJSON({ids}))
            """).ToListAsync(cancellationToken);
        await db.Database.SqlQuery<Guid>($"""
            SELECT Id AS Value FROM catalog.ProductVariants WITH (UPDLOCK, FORCESEEK(1(Id)))
            WHERE Id IN (SELECT v.Id FROM catalog.ProductVariants v WHERE v.ProductId IN (SELECT CAST(value AS uniqueidentifier) FROM OPENJSON({ids})))
            """).ToListAsync(cancellationToken);
    }

    /// <summary>Checks that every category, internal category and filter value named in the request exists.</summary>
    private async Task LoadChoicesAsync(BulkEditRequest request, Work work, CancellationToken cancellationToken)
    {
        List<Guid> Ids(params string[] names) => request.Changes.Where(c => names.Contains(c.Field)).SelectMany(c => c.Values ?? []).Select(Guid.Parse).Distinct().ToList();

        var categories = Ids(BulkEditFields.Category, BulkEditFields.AdditionalCategories);
        if (categories.Count > 0 && await db.Categories.CountAsync(c => categories.Contains(c.Id), cancellationToken) != categories.Count)
        {
            throw new BulkEditBlockedException("Invalid", "One of the chosen categories no longer exists.");
        }

        var collections = Ids(BulkEditFields.InternalCategories);
        if (collections.Count > 0 && await db.ProductCollections.CountAsync(c => collections.Contains(c.Id), cancellationToken) != collections.Count)
        {
            throw new BulkEditBlockedException("Invalid", "One of the chosen internal categories no longer exists.");
        }

        var rows = new List<ProductFilterValue>();
        foreach (var change in request.Changes.Where(c => c.Field == BulkEditFields.Filter))
        {
            var key = FilterDefinition.NormalizeKey(change.Key!);
            var filter = await db.FilterDefinitions.AsNoTracking().Include(d => d.Values).FirstOrDefaultAsync(d => d.Key == key, cancellationToken)
                ?? throw new BulkEditBlockedException("Invalid", $"The filter '{change.Key}' no longer exists.");
            var wanted = (change.Values ?? []).Select(FilterDefinition.NormalizeKey).Distinct().ToList();
            if (wanted.FirstOrDefault(v => filter.Values.All(x => x.Value != v)) is { } unknown)
            {
                throw new BulkEditBlockedException("Invalid", $"'{unknown}' is not a value of the filter {filter.NameEn}.");
            }

            if (!filter.IsMultiSelect && change.Action != BulkEditAction.Remove && wanted.Count > 1)
            {
                throw new BulkEditBlockedException("Invalid", $"The filter {filter.NameEn} takes one value only.");
            }

            work.Filters[change.Key!] = filter;
            foreach (var ids in work.Products.Keys.Chunk(1000))
            {
                rows.AddRange(await db.ProductFilterValues.AsTracking().Where(r => r.FilterId == filter.Id && ids.Contains(r.ProductId)).ToListAsync(cancellationToken));
            }
        }

        work.FilterRows = rows.ToLookup(r => (r.ProductId, r.FilterId));
    }

    private async Task ApplyAsync(BulkEditRequest request, Work work, CancellationToken cancellationToken)
    {
        var onProducts = request.Changes.Where(BulkEditFields.OnProducts).ToList();
        var onVariants = request.Changes.Where(BulkEditFields.OnVariants).ToList();
        var status = request.Changes.FirstOrDefault(c => c.Field == BulkEditFields.Status);
        foreach (var target in work.Targets.Where(t => t.Open))
        {
            var archived = target.Variant is { } v ? v.Status == ProductVariantStatus.Archived || target.Product.Status == ProductStatus.Archived : target.Product.Status == ProductStatus.Archived;
            if (archived && !request.IncludeArchived && !(status?.Action == BulkEditAction.Restore && target.Variant is null))
            {
                target.Skip("Archived", "It is archived.");
            }
        }

        // A product's price first: variants without a price of their own follow it.
        foreach (var target in work.ProductTargets)
        {
            foreach (var change in onProducts.Where(c => c.Field != BulkEditFields.Status).TakeWhile(_ => target.Open))
            {
                EditProduct(target, change, work);
            }
        }

        // Price before the prices worked out from it.
        var ordered = onVariants.Where(c => c.Field != BulkEditFields.Status)
            .OrderBy(c => c.Field switch { BulkEditFields.CostPrice => 0, BulkEditFields.Price or BulkEditFields.Margin => 1, _ => 2 }).ToList();
        var parents = work.ProductTargets.ToDictionary(t => t.Id);
        foreach (var target in work.VariantTargets)
        {
            foreach (var change in ordered.TakeWhile(_ => target.Open))
            {
                EditVariant(target, change, work, parents.GetValueOrDefault(target.Product.Id));
            }
        }

        CheckPrices(request, work);
        if (status is not null)
        {
            await ChangeStatusAsync(status, request.Changes.Count == 1, work, cancellationToken);
        }

        CheckNothingSellsForFree(work);
    }

    /// <summary>
    /// However the edit got there (a price given up, a supplier taken away, a product published), it may not leave a live variant
    /// without a price. One that was already like that doesn't stop other edits.
    /// </summary>
    private void CheckNothingSellsForFree(Work work)
    {
        var targets = work.Targets.ToDictionary(t => t.Id);
        foreach (var product in work.Products.Values.Where(p => p.Status == ProductStatus.Active))
        {
            var wasLive = db.Entry(product).Property(p => p.Status).OriginalValue == ProductStatus.Active;
            foreach (var variant in work.Variants[product.Id].Where(v => v.Status == ProductVariantStatus.Active && !CatalogLifecycle.HasPrice(v, product)))
            {
                var before = db.Entry(variant);
                var touched = before.Property(v => v.Status).OriginalValue != ProductVariantStatus.Active
                    || before.Property(v => v.PriceOverride).OriginalValue != variant.PriceOverride
                    || before.Property(v => v.FulfillmentMode).OriginalValue != variant.FulfillmentMode;
                if (touched && targets.TryGetValue(variant.Id, out var edited))
                {
                    edited.Block("NeedsPrice", "It has no price, so it can't be sold.");
                }
                else if ((!wasLive || product.Price != work.OldProductPrices[product.Id]) && targets.TryGetValue(product.Id, out var parent))
                {
                    parent.Block("LiveVariantNeedsPrice", $"Its variant {variant.Sku} is switched on but has no price, so it would sell for nothing.", variant.Sku);
                }
            }
        }
    }

    // ---------- products ----------

    private void EditProduct(Target target, BulkEditChange change, Work work)
    {
        var product = target.Product;
        var text = change.Action == BulkEditAction.Clear ? null : change.Text;
        switch (change.Field)
        {
            case BulkEditFields.Price:
                var price = Moved(change, product.Price);
                if (price < 0 || price > ProductPublishGuard.MaxPrice)
                {
                    target.Block("PriceOutOfRange", $"The new price would be {price:0.00}.", $"{price:0.00}");
                    return;
                }

                if (price <= 0 && product.Status == ProductStatus.Active)
                {
                    target.Block("LiveNeedsPrice", "It is live, so its price can't become zero.");
                    return;
                }

                product.ChangePrice(price);
                break;
            case BulkEditFields.SortOrder:
                product.SetSortOrder((int)change.Amount!.Value);
                break;
            case BulkEditFields.Name:
                var english = product.NameEn.Replace(change.Key!, change.Text ?? string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
                var arabic = product.NameAr.Replace(change.Key!, change.Text ?? string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
                if (english.Length is 0 or > 200 || arabic.Length > 200)
                {
                    target.Block("NameLength", "The new name would be empty or longer than 200 letters.");
                    return;
                }

                product.Update(arabic, english, product.DescriptionAr, product.DescriptionEn);
                break;
            case BulkEditFields.DescriptionEn:
                product.Update(product.NameAr, product.NameEn, product.DescriptionAr, text!);
                break;
            case BulkEditFields.DescriptionAr:
                product.Update(product.NameAr, product.NameEn, text!, product.DescriptionEn);
                break;
            case BulkEditFields.AdditionalDescriptionEn:
                product.SetAdditionalDescription(text, product.AdditionalDescriptionAr);
                break;
            case BulkEditFields.AdditionalDescriptionAr:
                product.SetAdditionalDescription(product.AdditionalDescriptionEn, text);
                break;
            case BulkEditFields.UsageInstructions:
                product.SetUsageInstructions(ProductOptionDescriptionSanitizer.Sanitize(text));
                break;
            case BulkEditFields.Category:
                product.ChangeCategory(Guid.Parse(change.Values![0]));
                break;
            case BulkEditFields.AdditionalCategories:
                var categories = Merged(change, product.AdditionalCategories.Select(c => c.CategoryId));
                if (categories.Remove(product.CategoryId))
                {
                    target.Note("AlreadyMainCategory", "One of these categories is already its main category, so it was left out.");
                }

                foreach (var item in product.SetAdditionalCategories(categories))
                {
                    db.ProductCategories.Add(item);
                }

                break;
            case BulkEditFields.InternalCategories:
                foreach (var item in product.SetCollections(Merged(change, product.Collections.Select(c => c.CollectionId))))
                {
                    db.ProductCollectionItems.Add(item);
                }

                break;
            case BulkEditFields.Filter:
                TagFilter(product, change, work);
                break;
            case BulkEditFields.Badge:
                if (change.Action == BulkEditAction.Clear)
                {
                    product.SetBadge(null, null);
                }
                else
                {
                    product.SetBadge(change.Values![0], change.Values.ElementAtOrDefault(1), change.Key);
                }

                break;
            case BulkEditFields.MaxPerOrder:
                product.SetPurchaseControls((int?)change.Amount, product.MaxQuantityPerUserPerDay, product.RequiresManualReview, product.ExemptMembersFromPurchaseLimits);
                break;
            case BulkEditFields.MaxPerDay:
                product.SetPurchaseControls(product.MaxQuantityPerOrder, (int?)change.Amount, product.RequiresManualReview, product.ExemptMembersFromPurchaseLimits);
                break;
            case BulkEditFields.ManualReview:
                product.SetPurchaseControls(product.MaxQuantityPerOrder, product.MaxQuantityPerUserPerDay, bool.Parse(text!), product.ExemptMembersFromPurchaseLimits);
                break;
            case BulkEditFields.EliteExempt:
                product.SetPurchaseControls(product.MaxQuantityPerOrder, product.MaxQuantityPerUserPerDay, product.RequiresManualReview, bool.Parse(text!));
                break;
        }
    }

    private static HashSet<Guid> Merged(BulkEditChange change, IEnumerable<Guid> current)
    {
        var named = (change.Values ?? []).Select(Guid.Parse).ToHashSet();
        return change.Action switch
        {
            BulkEditAction.Add => [.. current, .. named],
            BulkEditAction.Remove => [.. current.Where(id => !named.Contains(id))],
            _ => named,
        };
    }

    private void TagFilter(Product product, BulkEditChange change, Work work)
    {
        var filter = work.Filters[change.Key!];
        var named = (change.Values ?? []).Select(FilterDefinition.NormalizeKey).ToHashSet();
        var ids = filter.Values.Where(v => named.Contains(v.Value)).Select(v => v.Id).ToHashSet();
        var rows = work.FilterRows[(product.Id, filter.Id)].ToList();

        // A filter that takes one value swaps it: adding a second would leave the product with two.
        var replaces = change.Action == BulkEditAction.Replace || (change.Action == BulkEditAction.Add && !filter.IsMultiSelect);
        db.ProductFilterValues.RemoveRange(rows.Where(r => change.Action == BulkEditAction.Remove ? ids.Contains(r.FilterValueId) : replaces && !ids.Contains(r.FilterValueId)));
        if (change.Action != BulkEditAction.Remove)
        {
            db.ProductFilterValues.AddRange(ids.Where(id => rows.All(r => r.FilterValueId != id)).Select(id => ProductFilterValue.Create(product.Id, filter.Id, id)));
        }
    }

    // ---------- variants ----------

    private static void EditVariant(Target target, BulkEditChange change, Work work, Target? parent)
    {
        var (variant, product) = (target.Variant!, target.Product);
        var clears = change.Action == BulkEditAction.Clear;
        if (Follows(variant, change, work) is { } follows)
        {
            if (change.Action == BulkEditAction.Inherit)
            {
                Follow(variant, change, work);
                return;
            }

            if (follows && parent is not null)
            {
                // Its product gets the same change, so it changes with it and goes on following.
                return;
            }

            if (follows && target.Notes.All(n => n.Code != "OwnValueNow"))
            {
                target.Note("OwnValueNow", "It followed its product for this; from now on it has its own.");
            }
        }

        switch (change.Field)
        {
            case BulkEditFields.Name:
                string? Renamed(string current) => current.Contains(change.Key!, StringComparison.OrdinalIgnoreCase)
                    ? current.Replace(change.Key!, change.Text ?? string.Empty, StringComparison.OrdinalIgnoreCase).Trim() : null;
                var groups = work.OptionGroups[product.Id].ToList();
                var (english, arabic) = (Renamed(VariantContent.NameEn(variant, product, groups)), Renamed(VariantContent.NameAr(variant, product, groups)));
                if (english?.Length is 0 or > 200 || arabic?.Length is 0 or > 200)
                {
                    target.Block("NameLength", "The new name would be empty or longer than 200 letters.");
                    return;
                }

                variant.SetNames(english ?? variant.NameEn, arabic ?? variant.NameAr);
                if (english is null && arabic is null)
                {
                    target.Notes.RemoveAll(n => n.Code == "OwnValueNow");
                }

                break;
            case BulkEditFields.DescriptionEn:
                variant.SetDescriptions(change.Text, variant.DescriptionAr);
                break;
            case BulkEditFields.DescriptionAr:
                variant.SetDescriptions(variant.DescriptionEn, change.Text);
                break;
            case BulkEditFields.VariantDescriptionAr:
                variant.SetAdditionalDescriptionAr(clears ? null : ProductOptionDescriptionSanitizer.Sanitize(change.Text));
                break;
            case BulkEditFields.Category:
                variant.SetCategory(Guid.Parse(change.Values![0]));
                break;
            case BulkEditFields.AdditionalCategories:
                variant.SetCategories(Merged(change, variant.HasOwnCategories ? variant.Categories.Select(c => c.CategoryId) : product.AdditionalCategories.Select(c => c.CategoryId)));
                break;
            case BulkEditFields.InternalCategories:
                variant.SetCollections(Merged(change, variant.HasOwnCollections ? variant.Collections.Select(c => c.CollectionId) : product.Collections.Select(c => c.CollectionId)));
                break;
            case BulkEditFields.Filter:
                var filter = work.Filters[change.Key!];
                var named = (change.Values ?? []).Select(FilterDefinition.NormalizeKey).ToHashSet();
                var picked = filter.Values.Where(v => named.Contains(v.Value)).Select(v => v.Id.ToString()).ToList();
                var answers = variant.Filters.Any(f => f.FilterId == filter.Id)
                    ? variant.FilterValues.Where(v => v.FilterId == filter.Id).Select(v => v.FilterValueId)
                    : work.FilterRows[(product.Id, filter.Id)].Select(v => v.FilterValueId);

                // A filter that takes one value swaps it, as it does on a product.
                var action = change.Action == BulkEditAction.Add && !filter.IsMultiSelect ? BulkEditAction.Replace : change.Action;
                variant.SetFilter(filter.Id, Merged(change with { Action = action, Values = picked }, answers));
                break;
            case BulkEditFields.MaxPerOrder or BulkEditFields.MaxPerDay or BulkEditFields.ManualReview or BulkEditFields.EliteExempt:
                var limits = VariantContent.Limits(variant, product);
                limits = change.Field switch
                {
                    BulkEditFields.MaxPerOrder => limits with { PerOrder = clears ? null : (int?)change.Amount },
                    BulkEditFields.MaxPerDay => limits with { PerUserPerDay = clears ? null : (int?)change.Amount },
                    BulkEditFields.ManualReview => limits with { RequiresManualReview = bool.Parse(change.Text!) },
                    _ => limits with { ExemptMembers = bool.Parse(change.Text!) },
                };
                variant.SetLimits(limits.PerOrder, limits.PerUserPerDay, limits.RequiresManualReview, limits.ExemptMembers);
                break;
            case BulkEditFields.Price when change.Action == BulkEditAction.Inherit:
                variant.SetPriceOverride(null);
                break;
            case BulkEditFields.Price when variant.PriceOverride is null && parent is not null:
                // Its product is part of the same edit. Moving both would move this variant's price twice.
                if (parent.State == BulkEditRowState.Blocked)
                {
                    target.Block("ProductBlocked", "It follows its product's price, and the product can't be changed.");
                }
                else
                {
                    target.Note("FollowsProduct", $"It follows its product's price: {work.OldProductPrices[product.Id]:0.00} → {product.Price:0.00}.",
                        $"{work.OldProductPrices[product.Id]:0.00}", $"{product.Price:0.00}");
                }

                break;
            case BulkEditFields.Price:
                if (variant.PriceOverride is null)
                {
                    target.Note("OwnPriceNow", "It followed its product's price; from now on it has its own.");
                }

                SetPrice(target, Moved(change, variant.PriceOverride ?? product.Price));
                break;
            case BulkEditFields.Margin:
                if (variant.CostPrice is not > 0)
                {
                    target.Block("NoCost", "It has no cost price, so a margin can't be worked out.");
                    return;
                }

                SetPrice(target, Rounded(variant.CostPrice.Value / (1 - change.Amount!.Value / 100m), change.Rounding));
                break;
            case BulkEditFields.CostPrice:
                if (!clears && change.Action != BulkEditAction.Set && variant.CostPrice is null)
                {
                    target.Block("NoCost", "It has no cost price to change.");
                    return;
                }

                var cost = clears ? (decimal?)null : Moved(change, variant.CostPrice ?? 0);
                if (cost is < 0 or > ProductPublishGuard.MaxPrice)
                {
                    target.Block("CostOutOfRange", "The new cost price would be below zero or too high.");
                    return;
                }

                variant.SetCostPrice(cost);
                break;
            case BulkEditFields.ComparePrice:
                var old = clears ? (decimal?)null
                    : change.Action == BulkEditAction.Set ? change.Amount
                    : Rounded(Normal(target) / (1 - change.Amount!.Value / 100m), change.Rounding);
                if (old > ProductPublishGuard.MaxPrice || (!clears && Normal(target) <= 0))
                {
                    target.Block("PriceOutOfRange", $"The new price would be {old:0.00}.", $"{old:0.00}");
                    return;
                }

                variant.SetComparePrice(old);
                break;
            case BulkEditFields.ElitePrice:
                variant.SetMemberPrice(clears ? null : Derived(target, change));
                break;
            case BulkEditFields.SalePrice:
                variant.SetSale(clears ? null : Derived(target, change), change.StartsOn, change.EndsOn);
                break;
            case BulkEditFields.LowStockThreshold:
                variant.Update(
                    variant.Sku, variant.PlanId, variant.PriceOverride, variant.ComparePrice, variant.SortOrder, variant.Status, variant.IsVisible,
                    variant.MembershipPlanId, (int)change.Amount!.Value, variant.CostPrice, variant.MemberPrice);
                break;
            case BulkEditFields.SortOrder:
                variant.Update(
                    variant.Sku, variant.PlanId, variant.PriceOverride, variant.ComparePrice, (int)change.Amount!.Value, variant.Status, variant.IsVisible,
                    variant.MembershipPlanId, variant.LowStockThreshold, variant.CostPrice, variant.MemberPrice);
                break;
            case BulkEditFields.Fulfillment:
                var mode = Enum.Parse<FulfillmentMode>(change.Text!);
                if (variant.SetFulfillmentMode(mode) is var previous && previous != mode)
                {
                    work.DeliveryChanges.Add((variant, previous));
                }

                break;
            case BulkEditFields.DeliveryCapacity:
                variant.SetManualDeliveryCapacity((int)change.Amount!.Value);
                break;
            case BulkEditFields.VariantDescription:
                variant.SetDescription(clears ? null : ProductOptionDescriptionSanitizer.Sanitize(change.Text), !clears && variant.ShowDescriptionInline);
                break;
        }
    }

    /// <summary>Whether the variant takes this from its product now; null when it is not something a variant can follow (its price has rules of its own).</summary>
    private static bool? Follows(ProductVariant variant, BulkEditChange change, Work work) => change.Field switch
    {
        BulkEditFields.Name => variant.NameEn is null && variant.NameAr is null,
        BulkEditFields.DescriptionEn => variant.DescriptionEn is null,
        BulkEditFields.DescriptionAr => variant.DescriptionAr is null,
        BulkEditFields.Category => variant.CategoryId is null,
        BulkEditFields.AdditionalCategories => !variant.HasOwnCategories,
        BulkEditFields.InternalCategories => !variant.HasOwnCollections,
        BulkEditFields.Filter => variant.Filters.All(f => f.FilterId != work.Filters[change.Key!].Id),
        BulkEditFields.MaxPerOrder or BulkEditFields.MaxPerDay or BulkEditFields.ManualReview or BulkEditFields.EliteExempt => !variant.HasOwnLimits,
        _ => null,
    };

    private static void Follow(ProductVariant variant, BulkEditChange change, Work work)
    {
        switch (change.Field)
        {
            case BulkEditFields.Name:
                variant.SetNames(null, null);
                break;
            case BulkEditFields.DescriptionEn:
                variant.SetDescriptions(null, variant.DescriptionAr);
                break;
            case BulkEditFields.DescriptionAr:
                variant.SetDescriptions(variant.DescriptionEn, null);
                break;
            case BulkEditFields.Category:
                variant.SetCategory(null);
                break;
            case BulkEditFields.AdditionalCategories:
                variant.SetCategories(null);
                break;
            case BulkEditFields.InternalCategories:
                variant.SetCollections(null);
                break;
            case BulkEditFields.Filter:
                variant.SetFilter(work.Filters[change.Key!].Id, null);
                break;
            default:
                variant.InheritLimits();
                break;
        }
    }

    private static decimal Normal(Target target) => target.Variant!.PriceOverride ?? target.Product.Price;

    private static void SetPrice(Target target, decimal price)
    {
        // Zero would sell it for free; following the product is a choice of its own.
        if (price <= 0 || price > ProductPublishGuard.MaxPrice)
        {
            target.Block("PriceOutOfRange", $"The new price would be {price:0.00}.", $"{price:0.00}");
            return;
        }

        target.Variant!.SetPriceOverride(price);
    }

    /// <summary>A sale or Elite price: typed, or a percentage below the normal price.</summary>
    private static decimal? Derived(Target target, BulkEditChange change)
    {
        var price = change.Action == BulkEditAction.Set ? change.Amount!.Value : Rounded(Normal(target) * (1 - change.Amount!.Value / 100m), change.Rounding);
        if (price <= 0)
        {
            target.Block("PriceOutOfRange", $"The new price would be {price:0.00}.", $"{price:0.00}");
        }

        return price;
    }

    private static decimal Moved(BulkEditChange change, decimal current) => change.Action switch
    {
        BulkEditAction.IncreasePercent => Rounded(current * (1 + change.Amount!.Value / 100m), change.Rounding),
        BulkEditAction.DecreasePercent => Rounded(current * (1 - change.Amount!.Value / 100m), change.Rounding),
        BulkEditAction.IncreaseAmount => Rounded(current + change.Amount!.Value, change.Rounding),
        BulkEditAction.DecreaseAmount => Rounded(current - change.Amount!.Value, change.Rounding),
        _ => decimal.Round(change.Amount!.Value, 2),
    };

    private static decimal Rounded(decimal price, BulkEditRounding rounding) => rounding switch
    {
        _ when price <= 0 => decimal.Round(price, 2),
        BulkEditRounding.Whole => Math.Max(1, decimal.Round(price, 0, MidpointRounding.AwayFromZero)),
        BulkEditRounding.Ends99 => Math.Ceiling(decimal.Round(price, 2) + 0.01m) - 0.01m,
        _ => decimal.Round(price, 2),
    };

    /// <summary>A running or coming sale has to stay below the normal price, including on variants that only follow a changed product.</summary>
    private void CheckPrices(BulkEditRequest request, Work work)
    {
        if (!request.Changes.Any(c => c.Field is BulkEditFields.Price or BulkEditFields.Margin or BulkEditFields.SalePrice or BulkEditFields.ElitePrice or BulkEditFields.ComparePrice))
        {
            return;
        }

        bool SaleBroken(ProductVariant v, decimal normal) => v.SalePrice is { } sale && (v.SaleEndsOn is null || v.SaleEndsOn > clock.UtcNow) && sale >= normal;
        foreach (var target in work.VariantTargets.Where(t => t.Open))
        {
            var normal = Normal(target);
            if (SaleBroken(target.Variant!, normal))
            {
                target.Block("SaleNotBelowPrice", $"Its sale price {target.Variant!.SalePrice:0.00} would not be below its price {normal:0.00}.",
                    $"{target.Variant.SalePrice:0.00}", $"{normal:0.00}");
                continue;
            }

            if (target.Variant!.MemberPrice >= normal)
            {
                target.Note("EliteNotBelowPrice", "Its Elite price is not below its normal price.");
            }

            if (target.Variant.ComparePrice is { } old && old <= normal)
            {
                target.Note("OldPriceNotAbove", "Its old price is not above its price, so no discount is shown.");
            }
        }

        foreach (var target in work.ProductTargets.Where(t => t.Open && t.Product.Price != work.OldProductPrices[t.Id]))
        {
            var following = work.Variants[target.Id].Where(v => v.PriceOverride is null && v.Status != ProductVariantStatus.Archived).ToList();
            if (following.Find(v => SaleBroken(v, target.Product.Price)) is { } broken)
            {
                target.Block("FollowerSaleNotBelowPrice", $"{broken.Sku} follows this price, and its sale price {broken.SalePrice:0.00} would not be below it.",
                    broken.Sku, $"{broken.SalePrice:0.00}");
            }
            else if (following.Count > 0)
            {
                target.Note("VariantsFollow", $"{following.Count} variants follow this price: {string.Join(", ", following.Take(3).Select(v => v.Sku))}",
                    following.Count.ToString(), string.Join(", ", following.Take(3).Select(v => v.Sku)));
            }
            else if (request.Scope == BulkEditScope.Products)
            {
                target.Note("NoVariantFollows", "Every variant has its own price, so what customers pay doesn't change.");
            }
        }
    }

    // ---------- status ----------

    private async Task ChangeStatusAsync(BulkEditChange change, bool only, Work work, CancellationToken cancellationToken)
    {
        var publishing = change.Action == BulkEditAction.Activate ? work.ProductTargets.Where(t => t.Open).Select(t => t.Id).ToHashSet() : [];
        var ready = change.Action == BulkEditAction.Activate ? await DeliverableAsync(work, cancellationToken) : [];

        // Variants first, so a product goes live with something to sell.
        foreach (var target in work.VariantTargets.Where(t => t.Open && BulkEditFields.OnVariants(change)))
        {
            var variant = target.Variant!;
            switch (change.Action)
            {
                case BulkEditAction.Activate when variant is { Status: ProductVariantStatus.Active, IsVisible: true }:
                    break;
                case BulkEditAction.Activate when !CatalogLifecycle.HasPrice(variant, target.Product):
                    target.Block("NeedsPrice", "It has no price, so it can't be sold.");
                    break;
                case BulkEditAction.Activate:
                    variant.Activate();
                    if (target.Product.Status != ProductStatus.Active && !publishing.Contains(target.Product.Id))
                    {
                        target.Note("ProductNotLive", "Customers won't see it until its product is published.");
                    }

                    if (!ready.Contains(variant.Id))
                    {
                        target.Note("NothingToDeliver", "It will be visible but can't be bought yet: it has no stock or delivery set up.");
                    }

                    break;
                case BulkEditAction.Deactivate when variant.Status == ProductVariantStatus.Active:
                    variant.Deactivate();
                    break;
                case BulkEditAction.Deactivate when variant.Status != ProductVariantStatus.Inactive:
                    target.Decline(only, "NotLive", "It is not live.");
                    break;
                case BulkEditAction.Archive:
                    variant.Archive();
                    break;
            }
        }

        var untouchable = work.VariantTargets.Where(t => !t.Open).Select(t => t.Id).ToHashSet();
        foreach (var target in work.ProductTargets.Where(t => t.Open))
        {
            var product = target.Product;
            switch (change.Action)
            {
                case BulkEditAction.Activate when product.Status == ProductStatus.Archived:
                    target.Decline(only, "RestoreFirst", "It is archived. Restore it as a draft first.");
                    break;
                case BulkEditAction.Activate when product.Status != ProductStatus.Active:
                    var variants = work.Variants[product.Id].Where(v => !untouchable.Contains(v.Id)).ToList();
                    if (ProductPublishGuard.Check(product, variants.Where(v => v.Status != ProductVariantStatus.Archived).Select(v => v.PriceOverride)) is { IsFailure: true } refused)
                    {
                        target.Block(refused.Error == Application.Errors.CatalogErrors.ProductNotPublishablePrice ? "NeedsPrice" : "NeedsVariant", refused.Error.Description);
                        break;
                    }

                    product.Activate();
                    if (CatalogLifecycle.ActivateDrafts(product, variants) is { Count: > 0 } left)
                    {
                        target.Note("DraftsWithoutPrice", $"{left.Count} of its variants stay drafts because they have no price.", left.Count.ToString());
                    }

                    if (!variants.Any(v => v.Status == ProductVariantStatus.Active))
                    {
                        target.Note("NoLiveVariant", "None of its variants is live, so customers can't buy it.");
                    }
                    else if (!variants.Any(v => v.Status == ProductVariantStatus.Active && ready.Contains(v.Id)))
                    {
                        target.Note("NothingToDeliver", "It will be visible but can't be bought yet: it has no stock or delivery set up.");
                    }

                    break;
                case BulkEditAction.Deactivate when product.Status == ProductStatus.Active:
                    product.Deactivate();
                    break;
                case BulkEditAction.Deactivate when product.Status != ProductStatus.Inactive:
                    target.Decline(only, "NotLive", "It is not live.");
                    break;
                case BulkEditAction.Archive when product.Status != ProductStatus.Archived:
                    product.Archive();
                    break;
                case BulkEditAction.Restore when product.Status == ProductStatus.Archived:
                    product.Unarchive();
                    break;
                case BulkEditAction.Restore:
                    target.Decline(only, "NotArchived", "It is not archived.");
                    break;
            }
        }
    }

    /// <summary>Variants a customer could really get: codes in stock, room for delivery by chat, or a supplier.</summary>
    private async Task<HashSet<Guid>> DeliverableAsync(Work work, CancellationToken cancellationToken)
    {
        var variants = work.Products.Keys.SelectMany(id => work.Variants[id]).ToList();
        var ready = variants
            .Where(v => v.FulfillmentMode is FulfillmentMode.SupplierFirst or FulfillmentMode.SupplierOnly
                || (v.FulfillmentMode == FulfillmentMode.ChatDelivery && v.ManualDeliveryCapacity is not 0))
            .Select(v => v.Id).ToHashSet();
        foreach (var ids in variants.Where(v => v.FulfillmentMode is FulfillmentMode.ManualOnly or FulfillmentMode.ManualFirst).Select(v => v.Id).Chunk(1000))
        {
            ready.UnionWith(await db.DigitalInventoryCodes
                .Where(c => ids.Contains(c.VariantId) && c.Status == InventoryCodeStatus.Available).Select(c => c.VariantId).Distinct().ToListAsync(cancellationToken));
        }

        return ready;
    }

    private void Audit(Work work, string? userId)
    {
        foreach (var (variant, previous) in work.DeliveryChanges)
        {
            db.InventoryAuditLogs.Add(InventoryAuditLog.Create(
                InventoryAuditAction.FulfillmentModeChanged, productId: variant.ProductId, variantId: variant.Id, performedByUserId: userId,
                details: $"{{\"previous\":\"{previous}\",\"new\":\"{variant.FulfillmentMode}\",\"bulk\":true}}"));
        }

        var variants = work.Variants.SelectMany(g => g).ToDictionary(v => v.Id);
        foreach (var variant in work.Changes.Select(VariantOf).OfType<Guid>().Distinct().Select(id => variants[id]))
        {
            db.InventoryAuditLogs.Add(InventoryAuditLog.Create(
                variant.Status == ProductVariantStatus.Archived ? InventoryAuditAction.VariantArchived : InventoryAuditAction.VariantUpdated,
                productId: variant.ProductId, variantId: variant.Id, performedByUserId: userId, details: "Bulk edit"));
        }
    }

    // ---------- what the admin sees ----------

    private async Task<BulkEditPlan> DescribeAsync(BulkEditRequest request, Work work, CancellationToken cancellationToken)
    {
        var fields = work.Changes.SelectMany(c =>
        {
            var type = CatalogHistoryModel.Types[c.EntityType];
            JsonObject before = CatalogHistoryModel.Read(c.BeforeJson), after = CatalogHistoryModel.Read(c.AfterJson);
            var key = VariantOf(c) is { } variantId ? (VariantKind, variantId) : (ProductKind, c.RootId);

            // A link that is added or removed is shown as the thing it points at.
            var names = c.Kind == CatalogChangeKind.Updated ? before.Select(p => p.Key).Union(after.Select(p => p.Key)).ToList() : [LinkOf(type)];
            return names.Select(n => (Key: key, Type: type, Property: n, Name: c.Kind == CatalogChangeKind.Updated ? n : c.EntityType, Before: before[n], After: after[n]));
        }).ToList();
        var shown = await CatalogHistoryNames.LoadAsync(
            db, permissions, fields.SelectMany(f => new[] { (f.Type, f.Property, f.Before), (f.Type, f.Property, f.After) }), cancellationToken);
        var changed = fields.ToLookup(f => f.Key, f => new CatalogChangeFieldDto(f.Name, shown.Show(f.Type, f.Property, f.Before), shown.Show(f.Type, f.Property, f.After)));

        var rows = new List<BulkEditRow>();
        foreach (var target in work.Targets)
        {
            var kind = target.Variant is null ? ProductKind : VariantKind;
            var edits = target.Open ? changed[(kind, target.Id)].ToList() : [];
            rows.Add(new BulkEditRow(
                kind, target.Id, target.Product.Id, target.Product.NameEn, target.Variant?.Sku ?? target.Product.ParentSku, target.StatusBefore,
                target.State ?? (edits.Count > 0 ? BulkEditRowState.Changed : BulkEditRowState.Unchanged), false, target.Notes, edits));
        }

        var chosen = work.VariantTargets.Select(t => t.Id).ToHashSet();
        foreach (var variant in work.Variants.SelectMany(g => g).Where(v => !chosen.Contains(v.Id) && changed.Contains((VariantKind, v.Id))))
        {
            var product = work.Products[variant.ProductId];
            rows.Add(new BulkEditRow(
                VariantKind, variant.Id, product.Id, product.NameEn, variant.Sku, nameof(ProductVariantStatus.Draft), BulkEditRowState.Changed, true,
                [new BulkEditNote("ActivatedWithProduct", "It goes live with its product.", [])], [.. changed[(VariantKind, variant.Id)]]));
        }

        List<BulkEditNotApplicable> elsewhere = [];
        foreach (var change in request.Changes)
        {
            if (work.ProductTargets.Count > 0 && !BulkEditFields.OnProducts(change))
            {
                elsewhere.Add(new(change.Field, ProductKind, work.ProductTargets.Count));
            }

            if (work.VariantTargets.Count > 0 && !BulkEditFields.OnVariants(change))
            {
                elsewhere.Add(new(change.Field, VariantKind, work.VariantTargets.Count));
            }
        }

        int Count(BulkEditRowState state) => rows.Count(r => r.State == state && !r.Dependent);
        return new BulkEditPlan(
            Fingerprint(work), work.ProductTargets.Count, work.VariantTargets.Count,
            work.ProductTargets.Count(t => t.StatusBefore == nameof(ProductStatus.Active)) + work.VariantTargets.Count(t => t.StatusBefore == nameof(ProductVariantStatus.Active)),
            Count(BulkEditRowState.Changed), rows.Count(r => r.Dependent), Count(BulkEditRowState.Unchanged), Count(BulkEditRowState.Skipped), Count(BulkEditRowState.Blocked),
            elsewhere, rows);
    }

    /// <summary>The variant a change belongs to: the variant itself, or one of its own links (whose key starts with the variant's id).</summary>
    private static Guid? VariantOf(CatalogChange change) =>
        change.EntityType == VariantKind || typeof(IVariantPart).IsAssignableFrom(CatalogHistoryModel.Types[change.EntityType]) ? Guid.Parse(change.EntityKey[..36]) : null;

    private static string LinkOf(Type type) => type.Name switch
    {
        nameof(VariantCategory) => nameof(VariantCategory.CategoryId),
        nameof(VariantCollectionItem) => nameof(VariantCollectionItem.CollectionId),
        nameof(VariantFilter) => nameof(VariantFilter.FilterId),
        nameof(VariantFilterValue) => nameof(VariantFilterValue.FilterValueId),
        nameof(ProductCategory) => nameof(ProductCategory.CategoryId),
        "ProductCollectionItem" => "CollectionId",
        nameof(ProductFilterValue) => nameof(ProductFilterValue.FilterValueId),
        _ => throw new InvalidOperationException($"Bulk edit doesn't create or delete {type.Name}."),
    };

    /// <summary>
    /// Stands for exactly what the edit does: every changed value, before and after, and every record it leaves out. New links are
    /// told apart by what they join, since their own ids are made up again each time.
    /// </summary>
    private static string Fingerprint(Work work)
    {
        var lines = work.Changes.Select(c =>
        {
            var link = c.Kind == CatalogChangeKind.Updated ? null : LinkOf(CatalogHistoryModel.Types[c.EntityType]);
            return link is null
                ? $"{c.EntityType}|{c.EntityKey}|{c.BeforeJson}|{c.AfterJson}"
                : $"{c.EntityType}|{VariantOf(c) ?? c.RootId}|{c.Kind}|{CatalogHistoryModel.Read(c.BeforeJson ?? c.AfterJson)[link]}";
        }).Concat(work.Targets.Where(t => !t.Open).Select(t => $"{t.State}|{t.Id}|{t.Notes[0].Code}")).Order(StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
    }
}
