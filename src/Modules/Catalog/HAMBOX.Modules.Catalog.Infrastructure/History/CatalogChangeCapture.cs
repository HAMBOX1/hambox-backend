using System.Text.Json.Nodes;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Collections;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.History;
using HAMBOX.Modules.Catalog.Domain.Images;
using HAMBOX.Modules.Catalog.Domain.Instructions;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Navigation;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Suppliers.Domain.Suppliers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace HAMBOX.Modules.Catalog.Infrastructure.History;

/// <summary>Turns what a context is about to save into history rows.</summary>
internal static class CatalogChangeCapture
{
    public static async Task<List<CatalogChange>> CollectAsync(DbContext source, DbContext catalog, CancellationToken cancellationToken)
    {
        // One look for edits is enough; every later read of the tracker would repeat it over everything an import has loaded.
        source.ChangeTracker.DetectChanges();
        var (sourceDetects, catalogDetects) = (source.ChangeTracker.AutoDetectChangesEnabled, catalog.ChangeTracker.AutoDetectChangesEnabled);
        source.ChangeTracker.AutoDetectChangesEnabled = catalog.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            return await ReadAsync(source, catalog, cancellationToken);
        }
        finally
        {
            source.ChangeTracker.AutoDetectChangesEnabled = sourceDetects;
            catalog.ChangeTracker.AutoDetectChangesEnabled = catalogDetects;
        }
    }

    private static async Task<List<CatalogChange>> ReadAsync(DbContext source, DbContext catalog, CancellationToken cancellationToken)
    {
        var found = new List<(EntityEntry Entry, CatalogChangeKind Kind, JsonObject? Before, JsonObject? After)>();
        foreach (var entry in source.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)
                || !CatalogHistoryModel.Covers(entry.Metadata.ClrType))
            {
                continue;
            }

            if (entry.State == EntityState.Added)
            {
                found.Add((entry, CatalogChangeKind.Created, null, Snapshot(entry, original: false)));
            }
            else if (entry.State == EntityState.Deleted)
            {
                found.Add((entry, CatalogChangeKind.Deleted, Snapshot(entry, original: true), null));
            }
            else
            {
                JsonObject before = [], after = [];
                foreach (var property in CatalogHistoryModel.Properties(entry.Metadata))
                {
                    var value = entry.Property(property.Name);
                    var old = CatalogHistoryModel.ToJson(property, value.OriginalValue);
                    var now = CatalogHistoryModel.ToJson(property, value.CurrentValue);
                    if (value.IsModified && !CatalogHistoryModel.Same(property, old, now))
                    {
                        before[property.Name] = old;
                        after[property.Name] = now;
                    }
                }

                if (after.Any(p => !CatalogHistoryModel.Stamps.Contains(p.Key)))
                {
                    found.Add((entry, CatalogChangeKind.Updated, before, after));
                }
            }
        }

        if (found.Count == 0)
        {
            return [];
        }

        var names = await Names.LoadAsync(found.Select(f => f.Entry.Entity), catalog, cancellationToken);
        return found.ConvertAll(f =>
        {
            var (rootType, rootId) = names.Root(f.Entry.Entity);
            return CatalogChange.Create(
                f.Entry.Metadata.ClrType.Name, CatalogHistoryModel.Key(f.Entry), names.Label(f.Entry.Entity),
                rootType, rootId, names.Of(rootType, rootId), f.Kind,
                f.Before is null ? null : CatalogHistoryModel.Write(f.Before),
                f.After is null ? null : CatalogHistoryModel.Write(f.After));
        });
    }

    private static JsonObject Snapshot(EntityEntry entry, bool original)
    {
        JsonObject values = [];
        foreach (var property in CatalogHistoryModel.Properties(entry.Metadata))
        {
            var value = entry.Property(property.Name);
            values[property.Name] = CatalogHistoryModel.ToJson(property, original ? value.OriginalValue : value.CurrentValue);
        }

        return values;
    }

    /// <summary>Finds which product or category a change belongs to, and what it is called.</summary>
    private sealed class Names
    {
        private readonly Dictionary<Guid, Guid> _variantProduct = [];
        private readonly Dictionary<Guid, Guid> _groupProduct = [];
        private readonly Dictionary<(string, Guid), string> _names = [];

        public static async Task<Names> LoadAsync(IEnumerable<object> entities, DbContext catalog, CancellationToken cancellationToken)
        {
            var names = new Names();
            foreach (var entry in catalog.ChangeTracker.Entries())
            {
                switch (entry.Entity)
                {
                    case ProductVariant v: names._variantProduct[v.Id] = v.ProductId; break;
                    case ProductOptionGroup g: names._groupProduct[g.Id] = g.ProductId; break;
                    case Product p: names._names[(nameof(Product), p.Id)] = p.NameEn; break;
                    case Category c: names._names[(nameof(Category), c.Id)] = c.NameEn; break;
                    case FilterDefinition f: names._names[(nameof(FilterDefinition), f.Id)] = f.NameEn; break;
                    case OptionGroupTemplate t: names._names[(nameof(OptionGroupTemplate), t.Id)] = t.Name; break;
                }
            }

            var list = entities.ToList();
            foreach (var ids in Missing(list.OfType<IVariantPart>().Select(o => o.VariantId), names._variantProduct.ContainsKey))
            {
                foreach (var v in await catalog.Set<ProductVariant>().IgnoreQueryFilters().AsNoTracking()
                             .Where(v => ids.Contains(v.Id)).Select(v => new { v.Id, v.ProductId }).ToListAsync(cancellationToken))
                {
                    names._variantProduct[v.Id] = v.ProductId;
                }
            }

            foreach (var ids in Missing(list.OfType<ProductOption>().Select(o => o.OptionGroupId), names._groupProduct.ContainsKey))
            {
                foreach (var g in await catalog.Set<ProductOptionGroup>().AsNoTracking()
                             .Where(g => ids.Contains(g.Id)).Select(g => new { g.Id, g.ProductId }).ToListAsync(cancellationToken))
                {
                    names._groupProduct[g.Id] = g.ProductId;
                }
            }

            foreach (var roots in list.Select(names.Root).Distinct().Where(r => !names._names.ContainsKey(r)).ToList().GroupBy(r => r.Type))
            {
                foreach (var ids in roots.Select(r => r.Id).Chunk(1000))
                {
                    var query = roots.Key switch
                    {
                        nameof(Product) => catalog.Set<Product>().IgnoreQueryFilters().Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, Name = x.NameEn }),
                        nameof(Category) => catalog.Set<Category>().IgnoreQueryFilters().Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, Name = x.NameEn }),
                        nameof(FilterDefinition) => catalog.Set<FilterDefinition>().Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, Name = x.NameEn }),
                        nameof(OptionGroupTemplate) => catalog.Set<OptionGroupTemplate>().Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, x.Name }),
                        _ => null,
                    };
                    foreach (var row in query is null ? [] : await query.ToListAsync(cancellationToken))
                    {
                        names._names[(roots.Key, row.Id)] = row.Name;
                    }
                }
            }

            foreach (var entity in list)
            {
                if (entity is ProductCollection or OptionDescriptionTemplate or StoreMenuItem)
                {
                    var (type, id) = names.Root(entity);
                    names._names[(type, id)] = names.Label(entity);
                }
            }

            return names;
        }

        public (string Type, Guid Id) Root(object entity) => entity switch
        {
            Product x => (nameof(Product), x.Id),
            ProductVariant x => (nameof(Product), x.ProductId),
            IVariantPart x => (nameof(Product), _variantProduct.GetValueOrDefault(x.VariantId)),
            ProductOptionGroup x => (nameof(Product), x.ProductId),
            ProductOption x => (nameof(Product), _groupProduct.GetValueOrDefault(x.OptionGroupId)),
            ProductPlan x => (nameof(Product), x.ProductId),
            ProductCategory x => (nameof(Product), x.ProductId),
            ProductCollectionItem x => (nameof(Product), x.ProductId),
            ProductImage x => (nameof(Product), x.ProductId),
            ProductInstructions x => (nameof(Product), x.ProductId),
            ProductFilterValue x => (nameof(Product), x.ProductId),
            SupplierProductMapping x => (nameof(Product), x.InternalProductId),
            Category x => (nameof(Category), x.Id),
            CategoryFacetSetting x => (nameof(Category), x.CategoryId),
            ProductCollection x => (nameof(ProductCollection), x.Id),
            FilterDefinition x => (nameof(FilterDefinition), x.Id),
            FilterValue x => (nameof(FilterDefinition), x.FilterId),
            OptionGroupTemplate x => (nameof(OptionGroupTemplate), x.Id),
            OptionGroupTemplateOption x => (nameof(OptionGroupTemplate), x.TemplateId),
            OptionDescriptionTemplate x => (nameof(OptionDescriptionTemplate), x.Id),
            StoreMenuItem x => (nameof(StoreMenuItem), x.Id),
            _ => throw new InvalidOperationException($"History does not know where {entity.GetType().Name} belongs."),
        };

        public string Of(string type, Guid id) => _names.GetValueOrDefault((type, id), string.Empty);

        public string Label(object entity) => entity switch
        {
            Product x => x.NameEn,
            ProductVariant x => x.Sku,
            ProductOptionGroup x => x.DisplayName,
            ProductOption x => x.Label,
            ProductPlan x => x.Name,
            ProductImage x => x.FileName,
            ProductInstructions x => x.Title,
            Category x => x.NameEn,
            CategoryFacetSetting x => x.GroupKey,
            ProductCollection x => x.Name,
            FilterDefinition x => x.NameEn,
            FilterValue x => x.LabelEn,
            OptionGroupTemplate x => x.Name,
            OptionGroupTemplateOption x => x.Label,
            OptionDescriptionTemplate x => x.Name,
            SupplierProductMapping x => x.ExternalProductId,
            StoreMenuItem x => x.LabelEn ?? x.LabelAr ?? x.Kind.ToString(),
            _ => string.Empty,
        };

        private static List<Guid[]> Missing(IEnumerable<Guid> ids, Func<Guid, bool> known) =>
            ids.Distinct().Where(id => !known(id)).Chunk(1000).ToList();
    }
}
