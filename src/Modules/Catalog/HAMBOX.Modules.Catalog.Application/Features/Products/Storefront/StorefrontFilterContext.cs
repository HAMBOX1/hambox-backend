using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.Categories.CategoryFilters;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.Products;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Application.Features.Products.Storefront;

/// <summary>Everything a customer has chosen on the products page.</summary>
/// <param name="CategoryIds">Any of these, each with all below it. A chosen category narrows a chosen one above it.</param>
/// <param name="Section">One of the store's top tabs: games, gift-cards, subscriptions or deals.</param>
/// <param name="Pinned">Filters a menu link came with (a brand, say): they stay for as long as they are chosen, also where the filter list has no such filter.</param>
public sealed record StorefrontSelection(
    string? SearchTerm = null,
    IReadOnlyCollection<Guid>? CategoryIds = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? Attributes = null,
    decimal? MinPrice = null,
    decimal? MaxPrice = null,
    bool InStockOnly = false,
    string? Section = null,
    IReadOnlyCollection<string>? Pinned = null);

/// <summary>
/// Which filters apply where the customer is, and what is left of their choices there. The product list, the filter panel and the
/// price range all start here, so a filter the customer cannot see never restricts what they get.
/// </summary>
internal sealed class StorefrontFilterContext
{
    private readonly ICatalogDbContext db;
    private readonly StorefrontSelection selection;
    private readonly bool canOfferAll;
    private readonly List<OfferedFilter> offered;

    /// <param name="Setting">Its row on the first chosen category's list that has it; null when no list says anything.</param>
    /// <param name="Conditions">"Show only when", one per list that offers it: any of them opens it. A null opens it always.</param>
    public sealed record OfferedFilter(string Key, CategoryFacetSetting? Setting, IReadOnlyList<CategoryFacetSetting?> Conditions);

    private StorefrontFilterContext(
        ICatalogDbContext db, StorefrontSelection selection, IReadOnlyList<Guid> scope, List<OfferedFilter> offered, bool canOfferAll,
        IReadOnlyDictionary<string, FilterDefinition> definitions)
    {
        (this.db, this.selection, this.offered, this.canOfferAll) = (db, selection, offered, canOfferAll);
        (Scope, Definitions) = (scope, definitions);
    }

    public IReadOnlyList<Guid> Scope { get; }

    /// <summary>The custom filters that may be shown here, by key.</summary>
    public IReadOnlyDictionary<string, FilterDefinition> Definitions { get; }

    /// <summary>The filters chosen that still apply here.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Attributes { get; private set; } = new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>Everything asked of a variant.</summary>
    public ProductOffers Offers { get; private set; } = null!;

    /// <summary>False when some admin list decides the order; true for "every filter", which reads alphabetically.</summary>
    public bool IsUnconfigured => canOfferAll && offered.All(o => o.Setting is null);

    /// <param name="purchasable">Finds which of these products' variants can be bought now; only used for "in stock only".</param>
    public static async Task<StorefrontFilterContext> CreateAsync(
        ICatalogDbContext db,
        StorefrontSelection selection,
        Func<IQueryable<Product>, CancellationToken, Task<IReadOnlyCollection<Guid>>>? purchasable,
        CancellationToken cancellationToken)
    {
        var tree = await CategoryTree.LoadAsync(db, cancellationToken);
        var chosen = tree.Deepest(selection.CategoryIds ?? []);
        var scope = chosen.SelectMany(tree.Descendants).Distinct().ToList();

        var settings = await db.CategoryFacetSettings.AsNoTracking().OrderBy(s => s.SortOrder).ToListAsync(cancellationToken);
        var lists = settings.ToLookup(s => s.CategoryId);
        var sources = (chosen.Count == 0 ? [CategoryFacetSetting.DefaultCategoryId] : chosen.Select(id => tree.Chain(id)
                .Append(CategoryFacetSetting.DefaultCategoryId)
                .Select(c => (Guid?)c)
                .FirstOrDefault(c => lists.Contains(c!.Value))))
            .Select(source => source is { } s && lists.Contains(s) ? source : null)
            .Distinct()
            .ToList();

        var chain = chosen.SelectMany(tree.Chain).ToHashSet();
        var active = await db.FilterDefinitions.AsNoTracking().Include(d => d.Values).ToListAsync(cancellationToken);
        var definitions = active
            .Where(d => d.IsActive && (d.GetScopeCategoryIds() is not { Count: > 0 } only || only.Any(chain.Contains)))
            .ToDictionary(d => d.Key, StringComparer.OrdinalIgnoreCase);
        var withheld = active.Select(d => d.Key).Where(k => !definitions.ContainsKey(k)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var rows = sources.Where(s => s is not null).SelectMany(s => lists[s!.Value]).Where(s => s.IsVisible).ToList();
        var offered = rows.GroupBy(s => s.GroupKey.ToLowerInvariant())
            .Select(g => new OfferedFilter(g.Key, g.First(), g.Select(s => HasCondition(s) ? s : null).ToList()))
            .ToList();
        var offerAll = sources.Contains(null);
        if (offerAll)
        {
            // Nothing configured for one of the chosen categories: it offers every filter there is.
            var keys = (await db.ProductOptionGroups.AsNoTracking().Select(g => g.Key).Distinct().ToListAsync(cancellationToken))
                .Concat(definitions.Keys)
                .Select(k => k.ToLowerInvariant())
                .Distinct()
                .ToList();
            var known = offered.ToDictionary(o => o.Key);
            offered = offered.Select(o => o with { Conditions = [null] })
                .Concat(keys.Where(k => !known.ContainsKey(k)).Select(k => new OfferedFilter(k, null, [null])))
                .ToList();
        }

        offered.RemoveAll(o => withheld.Contains(o.Key));
        var asked = (selection.Attributes ?? new Dictionary<string, IReadOnlyList<string>>()).Keys.Select(k => k.Trim().ToLowerInvariant()).ToHashSet();
        foreach (var key in (selection.Pinned ?? []).Select(k => k.Trim().ToLowerInvariant()).Distinct().Where(k => asked.Contains(k) && !withheld.Contains(k)))
        {
            var at = offered.FindIndex(o => o.Key == key);
            if (at < 0)
            {
                offered.Add(new OfferedFilter(key, null, [null]));
            }
            else
            {
                offered[at] = offered[at] with { Conditions = [null] };
            }
        }

        var context = new StorefrontFilterContext(db, selection, scope, offered, offerAll, definitions);
        await context.SettleAsync(purchasable, cancellationToken);
        return context;
    }

    /// <summary>The filters open to the customer now, in the admin's order.</summary>
    public IReadOnlyList<OfferedFilter> Offered() => offered.Where(o => IsOpen(o, Attributes)).ToList();

    /// <summary>The products of this section and search, in the chosen categories or, for the category counts, in all of them.</summary>
    public IQueryable<Product> InView(bool everyCategory = false, bool search = true)
    {
        var products = ProductQueryFilters.ApplyBaseFilters(
            db.Products.AsNoTracking(), search ? selection.SearchTerm : null, null, ProductStatus.Active, db: db, categoryScope: everyCategory ? null : Scope);
        bool Is(string section) => string.Equals(selection.Section, section, StringComparison.OrdinalIgnoreCase);

        // The tabs go by the English names, whatever language the store is shown in.
        if (Is("gift-cards"))
        {
            return products.Where(p => p.NameEn.Contains("gift") || db.Categories.Any(c => c.Id == p.CategoryId && c.NameEn.Contains("gift")));
        }

        var plans = db.Categories.Where(c => c.NameEn.Contains("subscription") || c.NameEn.Contains("membership") || c.NameEn.Contains("plus"));
        if (Is("subscriptions"))
        {
            return products.Where(p => p.NameEn.Contains("subscription") || p.NameEn.Contains("membership") || p.NameEn.Contains("plus")
                || plans.Any(c => c.Id == p.CategoryId));
        }

        return !Is("games") ? products : products.Where(p =>
            !p.NameEn.Contains("gift") && !p.NameEn.Contains("subscription") && !p.NameEn.Contains("membership")
            && !db.Categories.Any(c => c.Id == p.CategoryId
                && (c.NameEn.Contains("gift") || c.NameEn.Contains("subscription") || c.NameEn.Contains("membership"))));
    }

    /// <summary>What the customer gets.</summary>
    public IQueryable<Product> Products() => Offers.Apply(InView());

    /// <summary>
    /// Which variants of these products answer the choices, so a card can quote the price of what was asked for. Null when nothing
    /// was asked of the variants.
    /// </summary>
    public async Task<ILookup<Guid, Guid>?> MatchingVariantsAsync(IReadOnlyCollection<Guid> productIds, CancellationToken cancellationToken) =>
        Offers.IsOpen
            ? null
            : (await Offers.Variants().Where(v => productIds.Contains(v.ProductId)).Select(v => new { v.ProductId, v.Id }).ToListAsync(cancellationToken))
                .ToLookup(v => v.ProductId, v => v.Id);

    /// <summary>
    /// Drops the choices that no longer apply: a filter that is not on the list here, whose condition is no longer met, or that
    /// nothing here uses. Dropping one can close another, so it goes on until nothing changes.
    /// </summary>
    private async Task SettleAsync(Func<IQueryable<Product>, CancellationToken, Task<IReadOnlyCollection<Guid>>>? purchasable, CancellationToken cancellationToken)
    {
        var kept = (selection.Attributes ?? new Dictionary<string, IReadOnlyList<string>>())
            .GroupBy(a => a.Key.Trim().ToLowerInvariant())
            .Select(g => (g.Key, Values: (IReadOnlyList<string>)g.SelectMany(a => a.Value).Select(v => v.Trim().ToLowerInvariant()).Where(v => v.Length > 0).Distinct().ToList()))
            .Where(a => a.Values.Count > 0)
            .ToDictionary(a => a.Key, a => a.Values);
        if (kept.Count > 0)
        {
            // Judged by the category alone: a search with no results is no reason to lose the choices.
            var used = (await (await ProductOffers.ResolveAsync(db, new OfferFilter(CategoryScope: Scope), cancellationToken))
                    .CountAsync(InView(search: false), null, cancellationToken))
                .Keys.Select(k => k.Key).ToHashSet();
            var byKey = offered.ToDictionary(o => o.Key);
            while (kept.Keys.FirstOrDefault(k => !used.Contains(k) || !byKey.TryGetValue(k, out var filter) || !IsOpen(filter, kept)) is { } gone)
            {
                kept.Remove(gone);
            }
        }

        Attributes = kept;
        Offers = await ProductOffers.ResolveAsync(db, new OfferFilter(
            kept, selection.MinPrice, selection.MaxPrice, Scope,
            selection.InStockOnly && purchasable is not null ? await purchasable(InView(everyCategory: true), cancellationToken) : null,
            string.Equals(selection.Section, "deals", StringComparison.OrdinalIgnoreCase)), cancellationToken);
    }

    private static bool HasCondition(CategoryFacetSetting setting) =>
        !string.IsNullOrWhiteSpace(setting.DependsOnGroupKey) && setting.GetDependsOnValues().Count > 0;

    private static bool IsOpen(OfferedFilter filter, IReadOnlyDictionary<string, IReadOnlyList<string>> chosen) =>
        filter.Conditions.Any(c => c is null
            || (chosen.TryGetValue(c.DependsOnGroupKey!.ToLowerInvariant(), out var values)
                && values.Any(v => c.GetDependsOnValues().Contains(v, StringComparer.OrdinalIgnoreCase))));
}
