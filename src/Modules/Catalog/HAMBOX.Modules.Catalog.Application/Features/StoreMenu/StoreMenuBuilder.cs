using System.Text.Json;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.Products;
using HAMBOX.Modules.Catalog.Application.Features.Products.Storefront;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Navigation;
using HAMBOX.Modules.Catalog.Domain.Products;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace HAMBOX.Modules.Catalog.Application.Features.StoreMenu;

/// <summary>
/// Works out what customers see of the menu. An entry without published products behind it is left out, and so is a group with
/// nothing left in it; the admin gets the reason for each.
/// </summary>
internal sealed class StoreMenuBuilder
{
    private static readonly TimeSpan CountsLife = TimeSpan.FromMinutes(1);

    /// <summary>More than this under one brand would be a catalog, not a shortcut.</summary>
    private const int CategoriesPerBrand = 8;

    private sealed record CategoryInfo(Guid Id, string NameEn, string NameAr, bool IsActive, bool ShowWhenEmpty);

    private sealed record Brand(string Value, string LabelEn, string? LabelAr, int Count, IReadOnlyList<Guid> Categories);

    /// <summary>The slow part: what is on sale where. Kept for a minute; everything else is read afresh, so times and edits count at once.</summary>
    private sealed record Counts(
        IReadOnlyDictionary<Guid, int> ByCategory, IReadOnlyDictionary<string, int?> ByTarget, IReadOnlyDictionary<string, IReadOnlyList<Brand>?> Brands);

    private readonly ILookup<(string Tab, Guid? Parent), StoreMenuItem> rows;
    private readonly IReadOnlyDictionary<Guid, CategoryInfo> categories;
    private readonly CategoryTree tree;
    private readonly Counts counts;
    private readonly DateTimeOffset now;
    private readonly Dictionary<Guid, StoreMenuItemStateDto> states = [];

    private StoreMenuBuilder(IReadOnlyCollection<StoreMenuItem> items, IReadOnlyDictionary<Guid, CategoryInfo> categories, CategoryTree tree, Counts counts, DateTimeOffset now)
    {
        rows = items.OrderBy(i => i.SortOrder).ToLookup(i => (i.Tab, i.ParentId));
        (this.categories, this.tree, this.counts, this.now) = (categories, tree, counts, now);
    }

    public static async Task<(StoreMenuDto Menu, IReadOnlyDictionary<Guid, StoreMenuItemStateDto> States)> BuildAsync(
        ICatalogDbContext db, IReadOnlyCollection<StoreMenuItem> items, IMemoryCache? cache, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (items.Count == 0)
        {
            return (new StoreMenuDto([], []), new Dictionary<Guid, StoreMenuItemStateDto>());
        }

        var tree = await CategoryTree.LoadAsync(db, cancellationToken);
        var categories = await db.Categories.AsNoTracking()
            .Select(c => new CategoryInfo(c.Id, c.NameEn, c.NameAr, c.IsActive, c.ShowWhenEmpty)).ToDictionaryAsync(c => c.Id, cancellationToken);
        var targets = items.Where(i => i.Filters is not null).GroupBy(TargetKey).ToDictionary(g => g.Key, g => g.First());
        var brandKeys = items.Where(i => i.Kind == StoreMenuItemKind.Brands && i.FilterKey is not null).Select(i => i.FilterKey!).Distinct().Order().ToList();

        // Named after what it counts, so an edited menu never reads the counts of the old one.
        var name = $"store-menu:{string.Join('\n', targets.Keys.Order().Concat(brandKeys))}";
        if (cache is null || !cache.TryGetValue(name, out Counts? counts))
        {
            counts = await CountAsync(db, tree, targets, brandKeys, cancellationToken);
            cache?.Set(name, counts, CountsLife);
        }

        var builder = new StoreMenuBuilder(items, categories, tree, counts!, now);
        return (builder.Build(), builder.states);
    }

    // ---------- what is on sale where ----------

    private static string TargetKey(StoreMenuItem item) => $"{item.CategoryId}|{item.Filters}";

    private static async Task<Counts> CountAsync(
        ICatalogDbContext db, CategoryTree tree, IReadOnlyDictionary<string, StoreMenuItem> targets, IReadOnlyList<string> brandKeys, CancellationToken cancellationToken)
    {
        var onSale = ProductQueryFilters.ApplyBaseFilters(db.Products.AsNoTracking(), null, null, ProductStatus.Active, db: db);
        var everything = await ProductOffers.ResolveAsync(db, new OfferFilter(), cancellationToken);
        var filed = await StorefrontFilterPanel.FiledAsync(everything, onSale, cancellationToken);
        var byCategory = filed.SelectMany(f => tree.Chain(f.CategoryId).Select(id => (Category: id, f.ProductId))).Distinct()
            .GroupBy(f => f.Category).ToDictionary(g => g.Key, g => g.Count());

        var definitions = await db.FilterDefinitions.AsNoTracking().Include(d => d.Values).ToDictionaryAsync(d => d.Key, StringComparer.OrdinalIgnoreCase, cancellationToken);
        var optionKeys = (await db.ProductOptionGroups.AsNoTracking().Select(g => g.Key).Distinct().ToListAsync(cancellationToken)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Applies(string key, Guid? categoryId) => definitions.TryGetValue(key, out var definition)
            ? definition.IsActive && (definition.GetScopeCategoryIds() is not { Count: > 0 } only || (categoryId is { } id && tree.Chain(id).Any(only.Contains)))
            : optionKeys.Contains(key);

        var byTarget = new Dictionary<string, int?>();
        foreach (var (key, item) in targets)
        {
            var filters = item.GetFilters();
            if (!filters.Keys.All(k => Applies(k, item.CategoryId)))
            {
                byTarget[key] = null;
                continue;
            }

            var scope = item.CategoryId is { } id ? tree.Descendants(id) : [];
            var offers = await ProductOffers.ResolveAsync(db, new OfferFilter(filters, CategoryScope: scope), cancellationToken);
            byTarget[key] = await offers.Apply(ProductQueryFilters.ApplyBaseFilters(
                db.Products.AsNoTracking(), null, null, ProductStatus.Active, db: db, categoryScope: scope)).CountAsync(cancellationToken);
        }

        var brands = new Dictionary<string, IReadOnlyList<Brand>?>();
        var categoriesOf = filed.ToLookup(f => f.ProductId, f => f.CategoryId);
        foreach (var key in brandKeys)
        {
            if (!Applies(key, null) || !definitions.TryGetValue(key, out var definition))
            {
                brands[key] = null;
                continue;
            }

            var answers = (await everything.Answers(onSale).Where(a => a.Key == key).Select(a => new { a.ProductId, a.Value }).ToListAsync(cancellationToken))
                .GroupBy(a => a.Value, a => a.ProductId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Distinct().ToList(), StringComparer.OrdinalIgnoreCase);
            brands[key] = definition.Values
                .Where(v => v.IsActive && answers.ContainsKey(v.Value))
                .Select(v => new Brand(v.Value, v.LabelEn, v.LabelAr, answers[v.Value].Count,
                    answers[v.Value].SelectMany(p => categoriesOf[p].Distinct()).GroupBy(c => c).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Select(g => g.Key).ToList()))
                .OrderBy(b => b.LabelEn, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return new Counts(byCategory, byTarget, brands);
    }

    // ---------- what is shown ----------

    private StoreMenuDto Build()
    {
        var tabs = StoreMenuItem.Tabs.ToDictionary(t => t, t => Children(t, null));

        // An entry that opens a tab goes when that tab has nothing, which can empty another tab in turn.
        for (var again = true; again;)
        {
            again = false;
            foreach (var tab in StoreMenuItem.Tabs)
            {
                var kept = WithoutEmptyTabs(tabs[tab], tabs);
                again |= kept.Count == 0 && tabs[tab].Count > 0;
                tabs[tab] = kept;
            }
        }

        return new StoreMenuDto(
            StoreMenuItem.Tabs.Where(t => t != StoreMenuItem.ServiceTab && tabs[t].Count > 0).Select(t => new StoreMenuTabDto(t, tabs[t])).ToList(),
            tabs[StoreMenuItem.ServiceTab]);
    }

    private List<StoreMenuNodeDto> Children(string tab, Guid? parent) =>
        rows[(tab, parent)].Select(Show).OfType<StoreMenuNodeDto>().ToList();

    private StoreMenuNodeDto? Show(StoreMenuItem item)
    {
        var children = item.Kind switch
        {
            StoreMenuItemKind.Link => Children(item.Tab, item.Id),
            StoreMenuItemKind.Brands => Brands(item),
            _ => [],
        };
        var (problem, count) = Judge(item);
        var opens = problem == StoreMenuProblem.None;
        var holds = children.Exists(c => c.Kind != "banner");
        if (holds && problem == StoreMenuProblem.NoTarget)
        {
            problem = StoreMenuProblem.None; // a plain group
        }

        var shown = item.IsVisible && !(now < item.StartsOnUtc) && !(now >= item.EndsOnUtc) && (opens || holds
            || (item.Kind == StoreMenuItemKind.Banner && problem == StoreMenuProblem.NoTarget)); // a banner may simply say something
        if (item.Kind == StoreMenuItemKind.Banner && problem == StoreMenuProblem.NoTarget)
        {
            problem = StoreMenuProblem.None;
        }

        states[item.Id] = new StoreMenuItemStateDto(item.Id, shown, problem, count);
        if (!shown)
        {
            return null;
        }

        var category = item.CategoryId is { } id ? categories.GetValueOrDefault(id) : null;
        var labelEn = item.LabelEn ?? item.LabelAr ?? category?.NameEn ?? string.Empty;
        return new StoreMenuNodeDto(
            item.Id.ToString("D"), item.Kind.ToString().ToLowerInvariant(), labelEn, item.LabelAr ?? item.LabelEn ?? category?.NameAr ?? labelEn,
            item.TextEn ?? item.TextAr, item.TextAr ?? item.TextEn, item.ImageUrl, item.BackgroundColor, item.TextColor,
            opens ? item.CategoryId : null, opens && item.Filters is not null ? item.GetFilters() : null, opens ? item.Url : null, opens ? item.OpensTab : null, children);
    }

    private (StoreMenuProblem Problem, int? Count) Judge(StoreMenuItem item)
    {
        if (item.Kind == StoreMenuItemKind.Brands)
        {
            return item.FilterKey is null || counts.Brands.GetValueOrDefault(item.FilterKey) is not { } brands
                ? (StoreMenuProblem.FilterMissing, null)
                : (brands.Count == 0 ? StoreMenuProblem.Empty : StoreMenuProblem.None, null);
        }

        if (item.Url is not null || item.OpensTab is not null)
        {
            return (StoreMenuProblem.None, null);
        }

        if (item.CategoryId is null && item.Filters is null)
        {
            return (StoreMenuProblem.NoTarget, null);
        }

        if (item.CategoryId is { } id && Closed(id) is { } closed)
        {
            return (closed, null);
        }

        if (item.Filters is not null)
        {
            return counts.ByTarget.GetValueOrDefault(TargetKey(item)) is { } found
                ? (found == 0 ? StoreMenuProblem.Empty : StoreMenuProblem.None, found)
                : (StoreMenuProblem.FilterMissing, null);
        }

        var count = counts.ByCategory.GetValueOrDefault(item.CategoryId!.Value);
        return (count == 0 && !categories[item.CategoryId.Value].ShowWhenEmpty ? StoreMenuProblem.Empty : StoreMenuProblem.None, count);
    }

    /// <summary>Null when customers may enter the category.</summary>
    private StoreMenuProblem? Closed(Guid id)
    {
        if (!categories.ContainsKey(id))
        {
            return StoreMenuProblem.CategoryMissing;
        }

        return tree.Chain(id).All(c => categories.TryGetValue(c, out var category) && category.IsActive) ? null : StoreMenuProblem.CategoryInactive;
    }

    private List<StoreMenuNodeDto> Brands(StoreMenuItem item) =>
        item.FilterKey is null ? [] : (counts.Brands.GetValueOrDefault(item.FilterKey) ?? []).Select(brand =>
        {
            var filters = new Dictionary<string, IReadOnlyList<string>> { [item.FilterKey] = [brand.Value] };
            StoreMenuNodeDto Node(string id, string en, string? ar, Guid? category, IReadOnlyList<StoreMenuNodeDto> children) =>
                new(id, "link", en, ar ?? en, null, null, null, null, null, category, filters, null, null, children);
            var inside = brand.Categories.Where(c => Closed(c) is null).Take(CategoriesPerBrand).OrderBy(c => categories[c].NameEn, StringComparer.OrdinalIgnoreCase)
                .Select(c => Node($"{brand.Value}:{c:D}", categories[c].NameEn, categories[c].NameAr, c, [])).ToList();
            return Node($"brand:{brand.Value}", brand.LabelEn, brand.LabelAr, null, inside.Count > 1 ? inside : []);
        }).ToList();

    private List<StoreMenuNodeDto> WithoutEmptyTabs(IReadOnlyList<StoreMenuNodeDto> nodes, IReadOnlyDictionary<string, List<StoreMenuNodeDto>> tabs)
    {
        var kept = new List<StoreMenuNodeDto>();
        foreach (var node in nodes)
        {
            var children = node.Children.Count == 0 ? node.Children : WithoutEmptyTabs(node.Children, tabs);
            var closed = node.OpensTab is { } tab && tabs.GetValueOrDefault(tab) is not { Count: > 0 };
            var holds = children.Any(c => c.Kind != "banner");
            if (Guid.TryParse(node.Id, out var id) && closed)
            {
                states[id] = states[id] with { IsShown = holds, Problem = StoreMenuProblem.TabEmpty };
            }

            var goes = node.CategoryId is not null || node.Filters is not null || node.Url is not null || (node.OpensTab is not null && !closed);
            if (goes || holds || (node.Kind == "banner" && !closed))
            {
                kept.Add(closed ? node with { OpensTab = null, Children = children } : node with { Children = children });
            }
            else if (states.TryGetValue(id, out var state))
            {
                states[id] = state with { IsShown = false };
            }
        }

        return kept;
    }

    /// <summary>Changes whenever anything in the menu does.</summary>
    public static string Version(IEnumerable<StoreMenuItem> items) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(items.OrderBy(i => i.Id).Select(i => new
        {
            i.Id, i.Tab, i.ParentId, i.SortOrder, i.Kind, i.LabelEn, i.LabelAr, i.TextEn, i.TextAr, i.ImageUrl, i.BackgroundColor, i.TextColor,
            i.CategoryId, i.Filters, i.Url, i.OpensTab, i.FilterKey, i.IsVisible, i.StartsOnUtc, i.EndsOnUtc,
        }))))[..16];
}
