using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HAMBOX.Application.Abstractions;
using HAMBOX.Application.Variants;
using HAMBOX.Domain.Entities;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.History;
using HAMBOX.Modules.Catalog.Application.Services;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Collections;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.History;
using HAMBOX.Modules.Catalog.Domain.Images;
using HAMBOX.Modules.Catalog.Domain.Instructions;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Catalog.Infrastructure.Persistence;
using HAMBOX.Modules.Suppliers.Application.Abstractions;
using HAMBOX.Modules.Suppliers.Domain.Suppliers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;

namespace HAMBOX.Modules.Catalog.Infrastructure.History;

/// <summary>
/// Puts recorded records back. The changes are folded per record into "what it was before" and "what the operation left", then
/// compared with what is there now: a field somebody changed since is a conflict, never overwritten. The same plan feeds the
/// preview, the run, and the check after the run.
/// </summary>
internal sealed class CatalogRestorer(
    CatalogDbContext db,
    ISuppliersDbContext suppliers,
    ICatalogSuppliersTransactionService transaction,
    ICommerceVariantUsageProvider commerceUsage,
    ICommerceVariantRelocator commerceRelocator,
    CatalogOperationContext operation,
    ICurrentUserPermissions permissions,
    ILogger<CatalogRestorer> logger) : ICatalogRestorer
{
    private DbContext Suppliers => (DbContext)suppliers;

    private DbContext ContextOf(Type type) => type == typeof(SupplierProductMapping) ? Suppliers : db;

    private IEntityType ModelOf(Type type) => ContextOf(type).Model.FindEntityType(type)!;

    public async Task<CatalogRestorePlan> PreviewAsync(CatalogRestoreRequest request, CancellationToken cancellationToken)
    {
        var items = await PlanAsync(request, cancellationToken);
        var plan = await DescribeAsync(items, cancellationToken);
        db.ChangeTracker.Clear();
        Suppliers.ChangeTracker.Clear();
        return plan;
    }

    public async Task<CatalogRestoreOutcome> RestoreAsync(
        CatalogRestoreRequest request, string? expectedFingerprint, CancellationToken cancellationToken)
    {
        operation.Name = request.Scope == CatalogRestoreScope.BackToBefore ? "RestoreCatalogToPoint" : "RestoreOperation";
        operation.Source = CatalogOperationSource.Restore;
        operation.RestoredOperationId = request.OperationId;
        operation.Header = null;

        var restored = 0;
        var skipped = 0;
        List<(Guid VariantId, Guid ProductId)> moved = [];
        await transaction.ExecuteAsync(
            async ct =>
            {
                var items = await PlanAsync(request, ct);
                if (expectedFingerprint is { Length: > 0 } && Fingerprint(items) != expectedFingerprint)
                {
                    throw new CatalogRestoreBlockedException(
                        "The catalog changed after this restore was checked, so nothing was restored. Check it again to see what it would do now.");
                }

                var blocked = items.Where(i => i.Action == CatalogRestoreAction.Blocked).ToList();
                if (blocked.Count > 0 && !request.SkipBlocked)
                {
                    throw new CatalogRestoreBlockedException(
                        $"{blocked.Count} record{(blocked.Count == 1 ? "" : "s")} can't be restored, so nothing was. {blocked[0].Label}: {blocked[0].Reason}");
                }

                var work = items.Where(i => i.Works).ToList();
                skipped = blocked.Count;
                restored = work.Count;
                if (restored == 0)
                {
                    return;
                }

                db.ChangeTracker.AutoDetectChangesEnabled = Suppliers.ChangeTracker.AutoDetectChangesEnabled = false;
                work.ForEach(Apply);
                db.ChangeTracker.AutoDetectChangesEnabled = Suppliers.ChangeTracker.AutoDetectChangesEnabled = true;
                moved = work.Where(i => i.Type == typeof(ProductVariant) && i.Action == CatalogRestoreAction.Update && i.Target.ContainsKey(nameof(ProductVariant.ProductId)))
                    .Select(i => (i.Id, i.Target[nameof(ProductVariant.ProductId)]!.GetValue<Guid>())).ToList();
                await SaveAsync(ct);
                await RefreshCategoryImagesAsync(work, ct);
                foreach (var (variantId, productId) in moved)
                {
                    await suppliers.SupplierDerivedPrices.Where(p => p.InternalProductVariantId == variantId)
                        .ExecuteUpdateAsync(s => s.SetProperty(p => p.InternalProductId, productId), ct);
                }

                // Read everything back and plan again: a restore is only reported as done when nothing is left to restore.
                db.ChangeTracker.Clear();
                Suppliers.ChangeTracker.Clear();
                var left = (await PlanAsync(request, ct)).Where(i => i.Works).ToList();
                var undone = left.Where(l => work.Any(w => w.Type == l.Type && w.Key == l.Key)).ToList();
                if (undone.Count > 0)
                {
                    throw new CatalogRestoreBlockedException(
                        $"The restore did not hold for {undone.Count} records (first: {undone[0].Label}), so nothing was changed.");
                }

                db.ChangeTracker.Clear();
                Suppliers.ChangeTracker.Clear();
            },
            cancellationToken);

        foreach (var (variantId, productId) in moved)
        {
            try
            {
                await commerceRelocator.MoveVariantAsync(variantId, productId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Restore moved variant {VariantId} back but could not update its cart/alert rows", variantId);
            }
        }

        return new CatalogRestoreOutcome(restored, skipped, restored == 0 ? null : operation.Header?.Id);
    }

    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        operation.Pending.AddRange(await CatalogChangeCapture.CollectAsync(Suppliers, db, cancellationToken));
        await Suppliers.SaveChangesAsync(cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    // ---------- the plan ----------

    private sealed class Item
    {
        public required Type Type { get; init; }
        public required string Key { get; init; }
        public required CatalogChange Last { get; init; }
        public required bool ExistedBefore { get; init; }
        public required bool ExistsAfter { get; init; }

        /// <summary>The values to put back: the changed fields, or every field when the record has to be written again.</summary>
        public required JsonObject Target { get; init; }

        /// <summary>The values the operation left, which must still be there.</summary>
        public required JsonObject Expected { get; init; }
        public object? Current { get; set; }
        public CatalogRestoreAction Action { get; set; }
        public string? Reason { get; set; }
        public string Label => Last.Label.Length > 0 ? Last.Label : Last.RootLabel;
        public Guid Id => Guid.Parse(Key.AsSpan(0, 36));
        public bool Works => Action is CatalogRestoreAction.Update or CatalogRestoreAction.Remove or CatalogRestoreAction.BringBack;

        public void Block(string reason)
        {
            Action = CatalogRestoreAction.Blocked;
            Reason = reason;
        }
    }

    private async Task<List<Item>> PlanAsync(CatalogRestoreRequest request, CancellationToken cancellationToken)
    {
        // Planning only reads, thousands of times over; looking for edits on every read would dominate the whole run.
        db.ChangeTracker.AutoDetectChangesEnabled = Suppliers.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            return await BuildAsync(request, cancellationToken);
        }
        finally
        {
            db.ChangeTracker.AutoDetectChangesEnabled = Suppliers.ChangeTracker.AutoDetectChangesEnabled = true;
        }
    }

    private async Task<List<Item>> BuildAsync(CatalogRestoreRequest request, CancellationToken cancellationToken)
    {
        var changes = db.CatalogChanges.AsNoTracking();
        if (request.Scope == CatalogRestoreScope.BackToBefore)
        {
            var from = await changes.Where(c => c.OperationId == request.OperationId).MinAsync(c => (long?)c.Id, cancellationToken) ?? long.MaxValue;
            changes = changes.Where(c => c.Id >= from);
        }
        else
        {
            changes = changes.Where(c => c.OperationId == request.OperationId);
        }

        if (request.Roots is { Count: > 0 } roots)
        {
            var ids = roots.Select(r => Guid.Parse(r[(r.IndexOf(':') + 1)..])).Distinct().ToList();
            changes = changes.Where(c => ids.Contains(c.RootId));
        }

        var items = (await changes.OrderBy(c => c.Id).ToListAsync(cancellationToken))
            .Where(c => CatalogHistoryModel.Types.ContainsKey(c.EntityType))
            .GroupBy(c => (c.EntityType, c.EntityKey))
            .Select(g => Fold(CatalogHistoryModel.Types[g.Key.EntityType], g.Key.EntityKey, g.ToList()))
            .OfType<Item>()
            .ToList();

        foreach (var type in items.GroupBy(i => i.Type))
        {
            var current = await LoadAsync(type.Key, type.Select(i => i.Id), cancellationToken);
            foreach (var item in type)
            {
                item.Current = current.GetValueOrDefault(item.Key);
                Judge(item);
            }
        }

        await CheckTogetherAsync(items, cancellationToken);
        return items;
    }

    private Item? Fold(Type type, string key, List<CatalogChange> changes)
    {
        JsonObject target = [], expected = [];
        foreach (var change in changes)
        {
            foreach (var (name, value) in CatalogHistoryModel.Read(change.BeforeJson))
            {
                if (!target.ContainsKey(name))
                {
                    target[name] = value?.DeepClone();
                }
            }

            foreach (var (name, value) in CatalogHistoryModel.Read(change.AfterJson))
            {
                expected[name] = value?.DeepClone();
            }
        }

        var existedBefore = changes[0].Kind != CatalogChangeKind.Created;
        var existsAfter = changes[^1].Kind != CatalogChangeKind.Deleted;
        if (!existedBefore && !existsAfter)
        {
            return null;
        }

        var model = ModelOf(type);
        if (existedBefore && existsAfter)
        {
            foreach (var name in target.Select(p => p.Key).ToList())
            {
                if (!expected.ContainsKey(name) || model.FindProperty(name) is not { } property
                    || CatalogHistoryModel.Same(property, target[name], expected[name]))
                {
                    target.Remove(name);
                    expected.Remove(name);
                }
            }

            if (!target.Any(p => !CatalogHistoryModel.Stamps.Contains(p.Key)))
            {
                return null;
            }
        }

        return new Item
        {
            Type = type, Key = key, Last = changes[^1], ExistedBefore = existedBefore, ExistsAfter = existsAfter, Target = target, Expected = expected,
        };
    }

    /// <summary>What to do with one record, looking only at the record itself.</summary>
    private void Judge(Item item)
    {
        var exists = item.Current is not null;
        if (!item.ExistedBefore)
        {
            if (!exists || IsDeleted(item.Current))
            {
                item.Action = CatalogRestoreAction.Nothing;
            }
            else if (Changed(item).ToList() is { Count: > 0 } edited)
            {
                item.Block($"It was edited later ({string.Join(", ", edited)}).");
            }
            else
            {
                item.Action = CatalogRestoreAction.Remove;
            }

            return;
        }

        if (!item.ExistsAfter)
        {
            item.Action = exists ? CatalogRestoreAction.Nothing : CatalogRestoreAction.BringBack;
            return;
        }

        if (!exists)
        {
            item.Block("It was deleted later.");
            return;
        }

        if (IsDeleted(item.Current) && !item.Target.ContainsKey(nameof(ISoftDeletable.IsDeleted)))
        {
            item.Block("It was deleted later.");
            return;
        }

        var model = ModelOf(item.Type);
        var pending = item.Target.Where(p => !CatalogHistoryModel.Same(model.FindProperty(p.Key)!, Read(item, p.Key), p.Value)
            && !CatalogHistoryModel.Stamps.Contains(p.Key)).Select(p => p.Key).ToList();
        if (pending.Count == 0)
        {
            item.Action = CatalogRestoreAction.Nothing;
            return;
        }

        var later = Changed(item).Intersect(pending).ToList();
        if (later.Count > 0)
        {
            item.Block($"It was edited later ({string.Join(", ", later)}).");
            return;
        }

        item.Action = CatalogRestoreAction.Update;
    }

    /// <summary>Fields that no longer hold what the operation left in them.</summary>
    private IEnumerable<string> Changed(Item item)
    {
        var model = ModelOf(item.Type);
        return item.Expected
            .Where(p => !CatalogHistoryModel.Stamps.Contains(p.Key) && model.FindProperty(p.Key) is { } property
                && !CatalogHistoryModel.Same(property, Read(item, p.Key), p.Value))
            .Select(p => p.Key);
    }

    private JsonNode? Read(Item item, string property) => Read(item.Type, item.Current!, property);

    private JsonNode? Read(Type type, object entity, string property) =>
        CatalogHistoryModel.ToJson(ModelOf(type).FindProperty(property)!, ContextOf(type).Entry(entity).Property(property).CurrentValue);

    private static bool IsDeleted(object? entity) => entity is ISoftDeletable { IsDeleted: true };

    // ---------- rules between records ----------

    /// <summary>
    /// The rules that depend on other records. Blocking one record can make another impossible, so they are repeated until
    /// nothing more is blocked; everything they need is read once, up front.
    /// </summary>
    private async Task CheckTogetherAsync(List<Item> items, CancellationToken cancellationToken)
    {
        if (!items.Exists(i => i.Works))
        {
            return;
        }

        var byKey = items.ToDictionary(i => (i.Type, i.Key));
        var principals = await LoadPrincipalsAsync(items, cancellationToken);
        var dependents = await LoadDependentsAsync(items, cancellationToken);
        var rivals = await LoadRivalsAsync(items, cancellationToken);
        var inUse = await LoadCommercialUseAsync(items, cancellationToken);
        var categoryParents = items.Exists(i => i.Type == typeof(Category) && i.Works && i.Target.ContainsKey(nameof(Category.ParentId)))
            ? await db.Categories.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.ParentId, cancellationToken)
            : [];
        var siblings = await LoadSaleStateAsync(items, cancellationToken);

        int before;
        do
        {
            before = items.Count(i => i.Works);
            foreach (var item in items.Where(i => i.Works))
            {
                if (Problem(item) is { } reason)
                {
                    item.Block(reason);
                }
            }

            // A variant and its options are one thing: half of the options would be a different variant.
            foreach (var variant in items.Where(i => typeof(IVariantPart).IsAssignableFrom(i.Type) || i.Type == typeof(ProductVariant)).GroupBy(i => i.Id))
            {
                if (variant.FirstOrDefault(i => i.Action == CatalogRestoreAction.Blocked) is { } first)
                {
                    foreach (var other in variant.Where(i => i.Works))
                    {
                        other.Block($"Another part of this variant can't be restored: {first.Reason}");
                    }
                }
            }
        }
        while (items.Count(i => i.Works) < before);

        return;

        bool Gone(Type type, Guid id) =>
            byKey.TryGetValue((type, id.ToString("D")), out var item) && item.Works
                ? !WillLive(item)
                : !principals.Contains((type, id));

        JsonNode? Final(Type type, object entity, string key, string property) =>
            byKey.TryGetValue((type, key), out var item) && item.Works && item.Target.ContainsKey(property)
                ? item.Target[property]
                : Read(type, entity, property);

        string? Problem(Item item)
        {
            if (!WillLive(item))
            {
                if (inUse.TryGetValue(item.Id, out var use) && !typeof(IVariantPart).IsAssignableFrom(item.Type))
                {
                    return use;
                }

                // Created together, kept together: a product that has to stay keeps the variants and options it was created with.
                if (item.Action == CatalogRestoreAction.Remove)
                {
                    foreach (var reference in CatalogHistoryModel.References.Where(r => r.Owned && r.Dependent == item.Type))
                    {
                        if (Read(item, reference.Property)?.GetValue<Guid>() is { } ownerId
                            && byKey.TryGetValue((reference.Principal, ownerId.ToString("D")), out var owner)
                            && owner is { ExistedBefore: false, Action: CatalogRestoreAction.Blocked })
                        {
                            return $"The {Readable(reference.Principal)} it was created with stays: {owner.Reason}";
                        }
                    }
                }

                foreach (var (reference, key, entity, label) in dependents.GetValueOrDefault((item.Type, item.Id)) ?? [])
                {
                    var stays = byKey.TryGetValue((reference.Dependent, key), out var other) && other.Works
                        ? WillLive(other) && Final(reference.Dependent, entity, key, reference.Property)?.GetValue<Guid>() == item.Id
                        : true;
                    // Deleting a product or category the normal way leaves its own parts in place, so only a record this restore un-creates cares about them.
                    if (stays && (!reference.Owned || item.Action == CatalogRestoreAction.Remove))
                    {
                        return reference.Owned
                            ? $"Something was added to it later ({Readable(reference.Dependent)}{label})."
                            : $"It is still used by {Readable(reference.Dependent)}{label}.";
                    }
                }

                return null;
            }

            foreach (var (principal, id) in Belongings(item))
            {
                if (Gone(principal, id))
                {
                    return $"The {Readable(principal)} it belongs to no longer exists.";
                }
            }

            foreach (var (index, tuple, rowKey, rowEntity, rowLabel) in rivals.GetValueOrDefault((item.Type, item.Key)) ?? [])
            {
                var stillThere = !byKey.TryGetValue((item.Type, rowKey), out var other) || !other.Works
                    || (WillLive(other) && Tuple(index, p => Final(item.Type, rowEntity, rowKey, p)) == tuple);
                if (stillThere)
                {
                    return $"Its {string.Join(" + ", index.Properties.Select(p => p.Name))} is now used by another record{rowLabel}.";
                }
            }

            if (item.Type == typeof(Category) && item.Target.ContainsKey(nameof(Category.ParentId)))
            {
                var seen = new HashSet<Guid>();
                Guid? at = item.Id;
                while (at is { } id)
                {
                    if (!seen.Add(id))
                    {
                        return "It would become its own parent.";
                    }

                    at = byKey.TryGetValue((typeof(Category), id.ToString("D")), out var moved) && moved.Works && moved.Target.TryGetPropertyValue(nameof(Category.ParentId), out var parent)
                        ? parent?.GetValue<Guid>()
                        : categoryParents.GetValueOrDefault(id);
                }
            }

            return NotSellable(item);
        }

        string? NotSellable(Item item)
        {
            if (!item.Target.TryGetPropertyValue("Status", out var status) || status?.ToString() != "Active")
            {
                return null;
            }

            if (item.Type == typeof(ProductVariant))
            {
                var productId = Value<Guid>(item, nameof(ProductVariant.ProductId));
                var price = Value<decimal?>(item, nameof(ProductVariant.PriceOverride));
                return (price ?? siblings.Prices.GetValueOrDefault(productId)) > 0 ? null : "It would be on sale without a price.";
            }

            if (item.Type != typeof(Product))
            {
                return null;
            }

            var own = siblings.Variants.Where(v => v.ProductId == item.Id).ToList();
            foreach (var variant in items.Where(i => i.Type == typeof(ProductVariant) && i.Works))
            {
                own.RemoveAll(v => v.Id == variant.Id);
                if (WillLive(variant) && Value<Guid>(variant, nameof(ProductVariant.ProductId)) == item.Id)
                {
                    own.Add((variant.Id, item.Id, Value<ProductVariantStatus>(variant, "Status") == ProductVariantStatus.Active, Value<decimal?>(variant, nameof(ProductVariant.PriceOverride))));
                }
            }

            var productPrice = Value<decimal>(item, nameof(Product.Price));
            return own.Count == 0
                ? productPrice > 0 ? null : "It would be on sale without a price."
                : own.Exists(v => v.Active && (v.Price ?? productPrice) > 0) ? null : "It would be on sale without an active, priced variant.";
        }

        T? Value<T>(Item item, string property) =>
            (T?)CatalogHistoryModel.FromJson(
                ModelOf(item.Type).FindProperty(property)!,
                item.Target.TryGetPropertyValue(property, out var value) ? value : item.Current is null ? null : Read(item, property));
    }

    /// <summary>Whether the record is there, and not deleted, once the restore is done.</summary>
    private static bool WillLive(Item item) => item.Action switch
    {
        CatalogRestoreAction.Remove => false,
        CatalogRestoreAction.BringBack => true,
        _ => item.Target.TryGetPropertyValue(nameof(ISoftDeletable.IsDeleted), out var deleted)
            ? !deleted!.GetValue<bool>()
            : !IsDeleted(item.Current),
    };

    /// <summary>What the record will point at once restored. A record coming back from deletion must find all of it still there.</summary>
    private IEnumerable<(Type Principal, Guid Id)> Belongings(Item item)
    {
        foreach (var reference in CatalogHistoryModel.References.Where(r => r.Dependent == item.Type))
        {
            var value = item.Target.TryGetPropertyValue(reference.Property, out var restored) ? restored
                : item.Current is not null && item.Target.ContainsKey(nameof(ISoftDeletable.IsDeleted)) ? Read(item, reference.Property)
                : null;
            if (value is not null)
            {
                yield return (reference.Principal, value.GetValue<Guid>());
            }
        }
    }

    private async Task<HashSet<(Type, Guid)>> LoadPrincipalsAsync(List<Item> items, CancellationToken cancellationToken)
    {
        var wanted = new HashSet<(Type Type, Guid Id)>();
        foreach (var item in items.Where(i => i.Works))
        {
            wanted.UnionWith(Belongings(item));
        }

        var alive = new HashSet<(Type, Guid)>();
        foreach (var type in wanted.GroupBy(w => w.Type))
        {
            foreach (var (key, entity) in await LoadAsync(type.Key, type.Select(w => w.Id), cancellationToken))
            {
                if (!IsDeleted(entity))
                {
                    alive.Add((type.Key, Guid.Parse(key)));
                }
            }
        }

        return alive;
    }

    private async Task<Dictionary<(Type, Guid), List<(HistoryReference Reference, string Key, object Entity, string Label)>>> LoadDependentsAsync(
        List<Item> items, CancellationToken cancellationToken)
    {
        var result = new Dictionary<(Type, Guid), List<(HistoryReference, string, object, string)>>();
        foreach (var reference in CatalogHistoryModel.References)
        {
            var ids = items.Where(i => i.Works && i.Type == reference.Principal && !WillLive(i)).Select(i => i.Id).ToList();
            foreach (var entity in await WhereAsync(reference.Dependent, reference.Property, ids.Cast<object>(), cancellationToken))
            {
                if (IsDeleted(entity))
                {
                    continue;
                }

                var principal = (typeof(HistoryReference), Id: Read(reference.Dependent, entity, reference.Property)!.GetValue<Guid>());
                var entry = ContextOf(reference.Dependent).Entry(entity);
                if (!result.TryGetValue((reference.Principal, principal.Id), out var list))
                {
                    result[(reference.Principal, principal.Id)] = list = [];
                }

                var label = entity switch
                {
                    Product p => $" '{p.NameEn}'",
                    ProductVariant v => $" '{v.Sku}'",
                    Category c => $" '{c.NameEn}'",
                    ProductOption o => $" '{o.Label}'",
                    _ => string.Empty,
                };
                list.Add((reference, CatalogHistoryModel.Key(entry), entity, label));
            }
        }

        return result;
    }

    /// <summary>Other records that hold a value the restored record needs for itself (its SKU, its slug, its place in a list).</summary>
    private async Task<Dictionary<(Type, string), List<(IIndex Index, string Tuple, string Key, object Entity, string Label)>>> LoadRivalsAsync(
        List<Item> items, CancellationToken cancellationToken)
    {
        var result = new Dictionary<(Type, string), List<(IIndex, string, string, object, string)>>();
        foreach (var type in items.Where(i => i.Works && WillLive(i)).GroupBy(i => i.Type))
        {
            foreach (var index in ModelOf(type.Key).GetIndexes().Where(i => i.IsUnique))
            {
                var wanted = new List<(Item Item, string Tuple, object First)>();
                foreach (var item in type)
                {
                    var touches = item.Action == CatalogRestoreAction.BringBack || item.Target.ContainsKey(nameof(ISoftDeletable.IsDeleted))
                        || index.Properties.Any(p => item.Target.ContainsKey(p.Name));
                    JsonNode? Final(string p) => item.Target.TryGetPropertyValue(p, out var v) ? v : item.Current is null ? null : Read(item, p);
                    if (touches && Tuple(index, Final) is { } tuple)
                    {
                        wanted.Add((item, tuple, CatalogHistoryModel.FromJson(index.Properties[0], Final(index.Properties[0].Name))!));
                    }
                }

                var rows = (await WhereAsync(type.Key, index.Properties[0].Name, wanted.Select(w => w.First), cancellationToken))
                    .Select(e => (Entity: e, Key: CatalogHistoryModel.Key(ContextOf(type.Key).Entry(e)), Tuple: Tuple(index, p => Read(type.Key, e, p))))
                    .Where(r => r.Tuple is not null)
                    .ToLookup(r => r.Tuple!);
                foreach (var (item, tuple, _) in wanted)
                {
                    foreach (var row in rows[tuple].Where(r => r.Key != item.Key))
                    {
                        if (!result.TryGetValue((item.Type, item.Key), out var list))
                        {
                            result[(item.Type, item.Key)] = list = [];
                        }

                        list.Add((index, tuple, row.Key, row.Entity, row.Entity is Product p ? $" ('{p.NameEn}')" : string.Empty));
                    }
                }
            }
        }

        return result;
    }

    /// <summary>The values a unique index compares, or null when its filter leaves the record out.</summary>
    private static string? Tuple(IIndex index, Func<string, JsonNode?> value)
    {
        foreach (var clause in (index.GetFilter() ?? string.Empty).Split(" AND ", StringSplitOptions.RemoveEmptyEntries))
        {
            var name = clause[(clause.IndexOf('[') + 1)..clause.IndexOf(']')];
            var actual = value(name);
            var included = clause.EndsWith("IS NOT NULL", StringComparison.OrdinalIgnoreCase) ? actual is not null
                : clause.EndsWith("IS NULL", StringComparison.OrdinalIgnoreCase) ? actual is null
                : actual?.ToString() is "false" or "0";
            if (!included)
            {
                return null;
            }
        }

        return string.Join('\u0001', index.Properties.Select(p => value(p.Name)?.ToString().ToUpperInvariant() ?? "\u0000"));
    }

    /// <summary>Products and variants that orders or stock depend on: they can be switched off, but not taken away.</summary>
    private async Task<Dictionary<Guid, string>> LoadCommercialUseAsync(List<Item> items, CancellationToken cancellationToken)
    {
        var ids = items.Where(i => i.Works && !WillLive(i) && (i.Type == typeof(Product) || i.Type == typeof(ProductVariant))).Select(i => i.Id).ToList();
        var result = new Dictionary<Guid, string>();
        foreach (var chunk in ids.Chunk(1000))
        {
            foreach (var id in await db.DigitalInventoryCodes.AsNoTracking().Where(c => chunk.Contains(c.VariantId)).Select(c => c.VariantId)
                         .Union(db.InventoryBatches.AsNoTracking().Where(b => chunk.Contains(b.VariantId)).Select(b => b.VariantId))
                         .Union(db.InventoryReservations.AsNoTracking().Where(r => chunk.Contains(r.VariantId)).Select(r => r.VariantId))
                         .ToListAsync(cancellationToken))
            {
                result[id] = "It has stock codes. Deactivate or archive it instead.";
            }

            foreach (var id in await commerceUsage.GetOrderedAsync(chunk, cancellationToken))
            {
                result[id] = "Customers have ordered it. Deactivate or archive it instead.";
            }
        }

        return result;
    }

    private async Task<(List<(Guid Id, Guid ProductId, bool Active, decimal? Price)> Variants, Dictionary<Guid, decimal> Prices)> LoadSaleStateAsync(
        List<Item> items, CancellationToken cancellationToken)
    {
        bool Activates(Item i) => i.Works && i.Target["Status"]?.ToString() == "Active";
        var variants = new List<(Guid, Guid, bool, decimal?)>();
        var prices = new Dictionary<Guid, decimal>();
        foreach (var ids in items.Where(i => i.Type == typeof(Product) && Activates(i)).Select(i => i.Id).Chunk(1000))
        {
            variants.AddRange((await db.ProductVariants.AsNoTracking().Where(v => ids.Contains(v.ProductId))
                .Select(v => new { v.Id, v.ProductId, Active = v.Status == ProductVariantStatus.Active, v.PriceOverride }).ToListAsync(cancellationToken))
                .Select(v => (v.Id, v.ProductId, v.Active, v.PriceOverride)));
        }

        var parents = items.Where(i => i.Type == typeof(ProductVariant) && Activates(i))
            .Select(i => i.Target[nameof(ProductVariant.ProductId)]?.GetValue<Guid>() ?? (i.Current as ProductVariant)?.ProductId ?? Guid.Empty).Distinct();
        foreach (var ids in parents.Chunk(1000))
        {
            foreach (var p in await db.Products.IgnoreQueryFilters().AsNoTracking().Where(p => ids.Contains(p.Id)).Select(p => new { p.Id, p.Price }).ToListAsync(cancellationToken))
            {
                prices[p.Id] = p.Price;
            }
        }

        return (variants, prices);
    }

    // ---------- applying ----------

    private void Apply(Item item)
    {
        var context = ContextOf(item.Type);
        if (item.Action == CatalogRestoreAction.BringBack)
        {
            var entity = Activator.CreateInstance(item.Type, nonPublic: true)!;
            var added = context.Entry(entity);
            Write(added, item.Target);
            added.State = EntityState.Added;
            return;
        }

        var entry = context.Entry(item.Current!);
        if (item.Action == CatalogRestoreAction.Update)
        {
            Write(entry, item.Target);
            return;
        }

        if (item.Current is not ISoftDeletable)
        {
            entry.State = EntityState.Deleted;
            return;
        }

        // Hidden rather than erased, and its SKU or slug is given up so the same sheet can be imported again.
        // Those are recorded too, so undoing this restore gives them back.
        entry.Property(nameof(ISoftDeletable.IsDeleted)).CurrentValue = true;
        entry.Property(nameof(ISoftDeletable.DeletedOnUtc)).CurrentValue = DateTimeOffset.UtcNow;
        if (item.Type == typeof(Product))
        {
            entry.Property(nameof(Product.ParentSku)).CurrentValue = null;
        }
        else if (item.Type == typeof(Category))
        {
            var slug = (string)entry.Property(nameof(Category.Slug)).CurrentValue!;
            entry.Property(nameof(Category.Slug)).CurrentValue = $"{(slug.Length > 150 ? slug[..150] : slug)}--undone-{item.Id:N}";
        }
    }

    private static void Write(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry, JsonObject values)
    {
        foreach (var (name, value) in values)
        {
            if (entry.Metadata.FindProperty(name) is { } property)
            {
                entry.Property(name).CurrentValue = CatalogHistoryModel.FromJson(property, value);
            }
        }
    }

    /// <summary>A category without a picture shows its parent's, stored on it; restoring a picture or a parent has to refresh that.</summary>
    private async Task RefreshCategoryImagesAsync(List<Item> work, CancellationToken cancellationToken)
    {
        var ids = work.Where(i => i.Type == typeof(Category) && WillLive(i)
            && (i.Target.ContainsKey(nameof(Category.ImageUrl)) || i.Target.ContainsKey(nameof(Category.ParentId)))).Select(i => i.Id).ToList();
        if (ids.Count == 0)
        {
            return;
        }

        foreach (var category in await db.Categories.Where(c => ids.Contains(c.Id)).ToListAsync(cancellationToken))
        {
            await CategoryImageResolution.ApplyAndPropagateAsync(db, category, cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    // ---------- describing ----------

    private static string Fingerprint(List<Item> items) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
        items.OrderBy(i => i.Type.Name, StringComparer.Ordinal).ThenBy(i => i.Key, StringComparer.Ordinal)
            .Select(i => $"{i.Type.Name}|{i.Key}|{i.Action}|{i.Reason}|{i.Target.ToJsonString()}")))));

    private async Task<CatalogRestorePlan> DescribeAsync(List<Item> items, CancellationToken cancellationToken)
    {
        int Count(CatalogRestoreAction action) => items.Count(i => i.Action == action);
        var shown = items.Where(i => i.Action != CatalogRestoreAction.Nothing)
            .OrderBy(i => i.Action != CatalogRestoreAction.Blocked).ThenBy(i => i.Last.RootLabel, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Last.Id)
            .Take(500).ToList();
        var fields = shown.Select(i => i.Action is CatalogRestoreAction.Remove || i.Action == CatalogRestoreAction.BringBack || !i.ExistsAfter || !i.ExistedBefore
            ? []
            : i.Target.Where(p => !CatalogHistoryModel.Stamps.Contains(p.Key))
                .Select(p => (p.Key, Now: i.Current is null ? null : Read(i, p.Key), Then: p.Value)).ToList()).ToList();
        var names = await CatalogHistoryNames.LoadAsync(
            db, permissions, shown.Zip(fields).SelectMany(x => x.Second.SelectMany(f => new[] { (x.First.Type, f.Key, f.Now), (x.First.Type, f.Key, f.Then) })), cancellationToken);
        return new CatalogRestorePlan(
            Fingerprint(items), Count(CatalogRestoreAction.Update), Count(CatalogRestoreAction.Remove), Count(CatalogRestoreAction.BringBack),
            Count(CatalogRestoreAction.Nothing), Count(CatalogRestoreAction.Blocked),
            shown.Zip(fields).Select(x => new CatalogRestoreRow(
                x.First.Last.RootType, x.First.Last.RootId, x.First.Last.RootLabel, x.First.Type.Name, x.First.Key, x.First.Last.Label, x.First.Action, x.First.Reason,
                x.Second.ConvertAll(f => new CatalogRestoreField(f.Key, names.Show(x.First.Type, f.Key, f.Now), names.Show(x.First.Type, f.Key, f.Then))))).ToList());
    }

    private static string Readable(Type type) => type.Name switch
    {
        nameof(ProductVariant) => "variant",
        nameof(ProductVariantOption) => "a variant's options",
        nameof(VariantCategory) => "a variant's own categories",
        nameof(VariantCollectionItem) => "a variant's own internal categories",
        nameof(VariantFilter) or nameof(VariantFilterValue) => "a variant's own filter values",
        nameof(ProductOptionGroup) => "option group",
        nameof(ProductOption) => "option",
        nameof(ProductCategory) => "a product's extra categories",
        nameof(ProductCollectionItem) => "a product's internal categories",
        nameof(ProductCollection) => "internal category",
        nameof(ProductFilterValue) => "a product's filter values",
        nameof(ProductInstructions) => "instructions",
        nameof(ProductImage) => "image",
        nameof(CategoryFacetSetting) => "filter list",
        nameof(FilterDefinition) => "filter",
        nameof(FilterValue) => "filter value",
        nameof(SupplierProductMapping) => "supplier link",
        _ => type.Name.ToLowerInvariant(),
    };

    // ---------- loading by type ----------

    private async Task<Dictionary<string, object>> LoadAsync(Type type, IEnumerable<Guid> ids, CancellationToken cancellationToken) =>
        (await WhereAsync(type, typeof(IVariantPart).IsAssignableFrom(type) ? nameof(IVariantPart.VariantId) : "Id", ids.Cast<object>(), cancellationToken))
        .ToDictionary(e => CatalogHistoryModel.Key(ContextOf(type).Entry(e)));

    private Task<List<object>> WhereAsync(Type type, string property, IEnumerable<object> values, CancellationToken cancellationToken)
    {
        var propertyType = ModelOf(type).FindProperty(property)!.ClrType;
        return (Task<List<object>>)typeof(CatalogRestorer)
            .GetMethod(nameof(QueryAsync), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .MakeGenericMethod(type, propertyType)
            .Invoke(null, [ContextOf(type), property, values, cancellationToken])!;
    }

    private static async Task<List<object>> QueryAsync<TEntity, TProperty>(
        DbContext context, string property, IEnumerable<object> values, CancellationToken cancellationToken)
        where TEntity : class
    {
        var result = new List<object>();
        foreach (var chunk in values.Distinct().Cast<TProperty>().Chunk(1000))
        {
            result.AddRange(await context.Set<TEntity>().IgnoreQueryFilters()
                .Where(e => chunk.Contains(EF.Property<TProperty>(e, property))).ToListAsync(cancellationToken));
        }

        return result;
    }
}
