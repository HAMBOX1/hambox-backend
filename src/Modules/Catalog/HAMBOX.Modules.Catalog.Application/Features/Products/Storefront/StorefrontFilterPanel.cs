using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Contracts;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.Products;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Application.Features.Products.Storefront;

/// <summary>A category with something on sale, and how many products it has under the other choices.</summary>
public sealed record StorefrontCategoryCountDto(Guid Id, int Count);

/// <summary>The filter panel for one selection, all of it worked out together so its numbers always agree.</summary>
/// <param name="AppliedAttributes">The choices that still apply here; whatever else was asked for has been dropped.</param>
/// <param name="ResultCount">How many products the selection gives.</param>
public sealed record StorefrontFilterPanelDto(
    IReadOnlyList<ProductFacetGroupDto> Groups,
    IReadOnlyDictionary<string, IReadOnlyList<string>> AppliedAttributes,
    IReadOnlyList<StorefrontCategoryCountDto> Categories,
    int ResultCount,
    decimal? MinPrice,
    decimal? MaxPrice);

internal static class StorefrontFilterPanel
{
    public static async Task<StorefrontFilterPanelDto> BuildAsync(ICatalogDbContext db, StorefrontFilterContext context, CancellationToken cancellationToken)
    {
        var (min, max) = await PriceRangeAsync(db, context, cancellationToken);
        return new StorefrontFilterPanelDto(
            await GroupsAsync(db, context, cancellationToken),
            context.Attributes,
            await CategoriesAsync(db, context, cancellationToken),
            await context.Products().CountAsync(cancellationToken),
            min,
            max);
    }

    public static async Task<IReadOnlyList<ProductFacetGroupDto>> GroupsAsync(
        ICatalogDbContext db, StorefrontFilterContext context, CancellationToken cancellationToken)
    {
        var products = context.InView();
        var chosen = context.Attributes;

        // Everything there is here, then what is left of it under the choices. A filter's own choice never limits its own values.
        var everything = await ProductOffers.ResolveAsync(db, new OfferFilter(CategoryScope: context.Scope), cancellationToken);
        var here = await everything.CountAsync(products, null, cancellationToken);
        var left = context.Offers.IsOpen ? here : await context.Offers.CountAsync(products, null, cancellationToken);
        var byChosen = new Dictionary<string, Dictionary<(string Key, string Value), int>>();
        foreach (var key in chosen.Keys)
        {
            byChosen[key] = await context.Offers.CountAsync(products, key, cancellationToken);
        }

        var offered = context.Offered();
        var keys = offered.Select(o => o.Key).ToList();
        var labels = (await db.ProductOptionGroups.AsNoTracking()
                .Where(g => keys.Contains(g.Key))
                .Join(db.ProductOptions.AsNoTracking(), g => g.Id, o => o.OptionGroupId, (g, o) => new { g.Key, g.DisplayName, g.DisplayNameAr, o.Value, o.Label, o.LabelAr })
                .GroupBy(x => new { x.Key, x.Value })
                .Select(g => new
                {
                    g.Key.Key,
                    g.Key.Value,
                    Name = g.Max(x => x.DisplayName)!,
                    NameAr = g.Max(x => x.DisplayNameAr),
                    Label = g.Max(x => x.Label)!,
                    LabelAr = g.Max(x => x.LabelAr),
                })
                .ToListAsync(cancellationToken))
            .ToLookup(x => x.Key.ToLowerInvariant());

        var groups = new List<ProductFacetGroupDto>();
        foreach (var (key, setting, _) in offered)
        {
            var definition = context.Definitions.GetValueOrDefault(key);
            var picked = chosen.GetValueOrDefault(key) ?? [];
            var counts = byChosen.GetValueOrDefault(key, left);
            int Count(string value) => counts.GetValueOrDefault((key, value.ToLowerInvariant()));
            bool IsHere(string value) => here.ContainsKey((key, value.ToLowerInvariant()));
            bool IsPicked(string value) => picked.Contains(value.ToLowerInvariant());

            // The library's values in the admin's order, then what only the products' own options have, smallest first.
            var library = (definition?.Values ?? Enumerable.Empty<FilterValue>())
                .Where(v => IsPicked(v.Value) || (v.IsActive && (IsHere(v.Value) || definition!.ShowWhenEmpty)))
                .OrderBy(v => v.SortOrder).ThenBy(v => v.LabelEn, LogicalLabelOrder.Instance)
                .Select(v => new ProductFacetOptionDto(v.Value, v.LabelEn, Count(v.Value), v.LabelAr));
            var known = (definition?.Values ?? Enumerable.Empty<FilterValue>()).Select(v => v.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var own = labels[key]
                .Where(o => !known.Contains(o.Value) && (IsHere(o.Value) || IsPicked(o.Value)))
                .DistinctBy(o => o.Value.ToLowerInvariant())
                .OrderBy(o => o.Label, LogicalLabelOrder.Instance)
                .Select(o => new ProductFacetOptionDto(o.Value, o.Label, Count(o.Value), o.LabelAr));
            var options = library.Concat(own).ToList();

            // Nothing here uses it: the whole filter stays away, whatever "show when empty" says.
            if (!options.Any(o => IsHere(o.Value) || IsPicked(o.Value)))
            {
                continue;
            }

            var names = labels[key].FirstOrDefault();
            groups.Add(new ProductFacetGroupDto(
                key,
                setting?.DisplayNameEn ?? definition?.NameEn ?? names?.Name ?? key,
                options,
                setting?.DisplayNameAr ?? definition?.NameAr ?? names?.NameAr,
                definition?.IsMultiSelect ?? true,
                definition?.DefaultExpanded ?? true,
                definition is not null,
                setting?.IsSearchable ?? false));
        }

        return context.IsUnconfigured ? groups.OrderBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase).ToList() : groups;
    }

    /// <summary>The lowest and highest price among what answers the choices, leaving the price choice itself out.</summary>
    public static async Task<(decimal? Min, decimal? Max)> PriceRangeAsync(ICatalogDbContext db, StorefrontFilterContext context, CancellationToken cancellationToken)
    {
        var products = context.InView();
        var offers = context.Offers.AtAnyPrice();

        // A variant sells at its own price, else the product's.
        var prices = offers.Variants().Join(products, v => v.ProductId, p => p.Id, (v, p) => v.PriceOverride ?? p.Price);
        var found = new List<decimal?>
        {
            await prices.MinAsync(x => (decimal?)x, cancellationToken),
            await prices.MaxAsync(x => (decimal?)x, cancellationToken),
        };
        if (offers.PlainProductsCount)
        {
            var plain = offers.WithoutVariants(products).Select(p => (decimal?)p.Price);
            found.Add(await plain.MinAsync(cancellationToken));
            found.Add(await plain.MaxAsync(cancellationToken));
        }

        return (found.Min(), found.Max());
    }

    private static async Task<IReadOnlyList<StorefrontCategoryCountDto>> CategoriesAsync(
        ICatalogDbContext db, StorefrontFilterContext context, CancellationToken cancellationToken)
    {
        var tree = await CategoryTree.LoadAsync(db, cancellationToken);
        var all = context.InView(everyCategory: true);
        var here = await CountByCategoryAsync(tree, await ProductOffers.ResolveAsync(db, new OfferFilter(), cancellationToken), all, cancellationToken);
        var left = context.Offers.IsOpen ? here : await CountByCategoryAsync(tree, context.Offers.InEveryCategory(), all, cancellationToken);

        // An empty category the admin wants shown comes with those above it, or it would hang in the air.
        var states = await db.Categories.AsNoTracking().Select(c => new { c.Id, c.IsActive, c.ShowWhenEmpty }).ToDictionaryAsync(c => c.Id, cancellationToken);
        var shownEmpty = states.Values.Where(c => c.ShowWhenEmpty).Select(c => tree.Chain(c.Id))
            .Where(chain => chain.All(id => states.TryGetValue(id, out var c) && c.IsActive))
            .SelectMany(chain => chain);
        return here.Keys.Union(shownEmpty).Select(id => new StorefrontCategoryCountDto(id, left.GetValueOrDefault(id))).ToList();
    }

    /// <summary>How many of <paramref name="all"/> answer <paramref name="offers"/> in each category, those below it included.</summary>
    public static async Task<Dictionary<Guid, int>> CountByCategoryAsync(CategoryTree tree, ProductOffers offers, IQueryable<Product> all, CancellationToken cancellationToken) =>
        (await FiledAsync(offers, all, cancellationToken))
            // A product counts once in each category above it, however many ways it gets there.
            .SelectMany(x => tree.Chain(x.CategoryId).Select(id => (Category: id, x.ProductId)))
            .Distinct()
            .GroupBy(x => x.Category)
            .ToDictionary(g => g.Key, g => g.Count());

    /// <summary>The categories each of these products is in, itself or through a variant that answers.</summary>
    public static async Task<List<(Guid ProductId, Guid CategoryId)>> FiledAsync(ProductOffers offers, IQueryable<Product> all, CancellationToken cancellationToken)
    {
        var products = offers.Apply(all);
        var filed = products.Select(p => new { ProductId = p.Id, p.CategoryId })
            .Union(products.SelectMany(p => p.AdditionalCategories.Select(c => new { ProductId = p.Id, c.CategoryId })));
        var variants = offers.Variants().Where(v => all.Any(p => p.Id == v.ProductId));
        var ownFiled = variants.Where(v => v.CategoryId != null).Select(v => new { v.ProductId, CategoryId = v.CategoryId!.Value })
            .Union(variants.SelectMany(v => v.Categories.Select(c => new { v.ProductId, c.CategoryId })));
        return (await filed.ToListAsync(cancellationToken)).Concat(await ownFiled.ToListAsync(cancellationToken)).Select(x => (x.ProductId, x.CategoryId)).ToList();
    }
}
