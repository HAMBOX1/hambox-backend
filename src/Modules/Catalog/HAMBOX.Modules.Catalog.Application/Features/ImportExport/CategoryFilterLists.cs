using HAMBOX.Modules.Catalog.Application.Features.Categories.CategoryFilters;
using HAMBOX.Modules.Catalog.Domain.Categories;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Catalog.Application.Features.ImportExport;

/// <summary>
/// The stored filter lists as the Categories sheet describes them: what a category adds to the list it inherits, and what it
/// drops from it. The export writes these two and the import compares against the same two, so an untouched row changes nothing.
/// </summary>
public sealed class CategoryFilterLists(IEnumerable<CategoryFacetSetting> settings, Func<Guid, Guid?> parentOf)
{
    private readonly Dictionary<Guid, IReadOnlyList<CategoryFilterInput>> _own = settings
        .GroupBy(s => s.CategoryId)
        .ToDictionary(g => g.Key, g => (IReadOnlyList<CategoryFilterInput>)g.OrderBy(s => s.SortOrder)
            .Select(s => new CategoryFilterInput(s.GroupKey, s.DisplayNameEn, s.DisplayNameAr, s.IsVisible, s.DependsOnGroupKey, s.GetDependsOnValues(), s.IsSearchable))
            .ToList());

    public IEnumerable<string> StoredKeys => _own.Values.SelectMany(l => l).Select(i => i.GroupKey);

    public IReadOnlyList<CategoryFilterInput> Default => _own.GetValueOrDefault(CategoryFacetSetting.DefaultCategoryId) ?? [];

    /// <summary>The category's own list, hidden entries included; null when it has none and inherits.</summary>
    public IReadOnlyList<CategoryFilterInput>? Own(Guid categoryId) => _own.GetValueOrDefault(categoryId);

    /// <summary>The list that applies under this parent: its own, else the nearest ancestor's, else the store default.</summary>
    public IReadOnlyList<CategoryFilterInput> EffectiveFor(Guid? categoryId) => SourceFor(categoryId) is { } source ? _own[source] : [];

    /// <summary>Whose list applies to a category: its own id, an ancestor's, the store default's, or nobody's.</summary>
    public Guid? SourceFor(Guid? categoryId)
    {
        var seen = new HashSet<Guid>();
        for (var current = categoryId; current is { } id && seen.Add(id); current = parentOf(id))
        {
            if (_own.ContainsKey(id))
            {
                return id;
            }
        }

        return _own.ContainsKey(CategoryFacetSetting.DefaultCategoryId) ? CategoryFacetSetting.DefaultCategoryId : null;
    }

    public (IReadOnlyList<string> Added, IReadOnlyList<string> Dropped) Difference(Guid categoryId, Guid? parentId)
    {
        if (Own(categoryId) is not { } own)
        {
            return ([], []);
        }

        var shown = Shown(own);
        var inherited = Shown(EffectiveFor(parentId));
        return (shown.Except(inherited, StringComparer.OrdinalIgnoreCase).ToList(), inherited.Except(shown, StringComparer.OrdinalIgnoreCase).ToList());
    }

    public static IReadOnlyList<string> Shown(IEnumerable<CategoryFilterInput> list) =>
        list.Where(i => i.IsVisible).Select(i => i.GroupKey).ToList();
}

/// <summary>Works out the filter list each category row of a file asks for, parents first, without losing what the sheet has no column for.</summary>
internal sealed class CategoryFilterPlanner(
    CategoryFilterLists stored,
    IReadOnlyDictionary<string, (Guid Id, Guid? ParentId)> existing,
    IReadOnlyDictionary<string, string?> parentAfter,
    IReadOnlyDictionary<string, ParsedCategoryRow> rows,
    IEnumerable<string> knownKeys,
    List<string> warnings)
{
    /// <param name="List">The category's own list after the import; null when it goes on inheriting.</param>
    /// <param name="Before">The filters shown now.</param>
    /// <param name="After">The filters shown afterwards; null when the row does not change them.</param>
    public sealed record Outcome(IReadOnlyList<CategoryFilterInput>? List, IReadOnlyList<string> Before, IReadOnlyList<string>? After);

    private readonly Dictionary<string, string> _known = knownKeys.Concat(stored.StoredKeys)
        .GroupBy(k => k, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Outcome> _outcomes = new(StringComparer.OrdinalIgnoreCase);

    public Outcome Plan(ParsedCategoryRow row) =>
        _outcomes.TryGetValue(row.Slug, out var known) ? known : _outcomes[row.Slug] = Build(row);

    private Outcome Build(ParsedCategoryRow row)
    {
        var isKnown = existing.TryGetValue(row.Slug, out var category);
        var own = isKnown ? stored.Own(category.Id) : null;
        var (added, dropped) = isKnown ? stored.Difference(category.Id, category.ParentId) : ([], []);

        // A blank cell keeps what the category adds or drops today; ClearFields is how to say "nothing".
        var wantAdded = Wanted(row, row.FilterGroups, added, "FilterGroups");
        var wantDropped = Wanted(row, row.ExcludedFilterGroups, dropped, "ExcludedFilterGroups");
        if (Same(wantAdded, added) && Same(wantDropped, dropped))
        {
            return new(own, own is null ? [] : CategoryFilterLists.Shown(own), null);
        }

        var inherited = EffectiveAfter(parentAfter.GetValueOrDefault(row.Slug)).Where(i => i.IsVisible).ToList();
        var before = CategoryFilterLists.Shown(own ?? inherited);
        var target = inherited.Select(i => i.GroupKey).Concat(wantAdded)
            .Except(wantDropped, StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (Same(target, before))
        {
            return new(own, before, null);
        }

        // Entries already there keep their name, condition and place; one that is dropped is hidden, not forgotten.
        var list = (own ?? inherited).Select(i => i with { IsVisible = target.Contains(i.GroupKey) }).ToList();
        var listed = list.Select(i => i.GroupKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        list.AddRange(inherited.Where(i => target.Contains(i.GroupKey) && listed.Add(i.GroupKey)));
        list.AddRange(wantAdded.Where(k => target.Contains(k) && listed.Add(k)).Select(k => new CategoryFilterInput(k, null, null, true)));
        return new(list, before, CategoryFilterLists.Shown(list));
    }

    private IReadOnlyList<string> Wanted(ParsedCategoryRow row, IReadOnlyList<string>? cell, IReadOnlyList<string> current, string column)
    {
        if (cell is not { Count: > 0 })
        {
            return CatalogImportText.Names(row.ClearFields, column) ? [] : current;
        }

        foreach (var unknown in cell.Where(k => !_known.ContainsKey(k)))
        {
            warnings.Add(Say($"Category '{row.Slug}': no filter is called '{unknown}' ({column}), so it was left out.", $"الفئة «{row.Slug}»: لا يوجد فلتر باسم «{unknown}» ({column})، لذلك تم تجاهله."));
        }

        return cell.Where(_known.ContainsKey).Select(k => _known[k]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The list that applies at this category once the file is imported.</summary>
    private IReadOnlyList<CategoryFilterInput> EffectiveAfter(string? slug)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var current = slug; current is not null && seen.Add(current); current = parentAfter.GetValueOrDefault(current))
        {
            var own = rows.TryGetValue(current, out var row) ? Plan(row).List : existing.TryGetValue(current, out var category) ? stored.Own(category.Id) : null;
            if (own is not null)
            {
                return own;
            }
        }

        return stored.Default;
    }

    private static bool Same(IEnumerable<string> a, IEnumerable<string> b) => a.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(b);
}
