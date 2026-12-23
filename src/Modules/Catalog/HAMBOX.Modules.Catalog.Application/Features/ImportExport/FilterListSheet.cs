using System.Text.Json;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.Categories.CategoryFilters;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Catalog.Application.Features.ImportExport;

/// <summary>What a row of the Filter Lists sheet asks for. Set is a blank cell: add the filter, or change what the row fills in.</summary>
public enum FilterListOperation
{
    Set = 0,
    Remove = 1,
    Exclude = 2,
    Replace = 3,
    Inherit = 4,
}

/// <summary>One filter of one category's list. A row without a filter only shows that the category follows another list, unless it says Inherit.</summary>
public sealed record ParsedFilterListRow(
    int RowNumber, string CategorySlug, string? FilterKey, FilterListOperation Operation = FilterListOperation.Set,
    int? SortOrder = null, bool? IsVisible = null, string? NameEn = null, string? NameAr = null,
    string? ShowWhenFilter = null, IReadOnlyList<string>? ShowWhenValues = null,
    IReadOnlyList<string>? ClearFields = null, IReadOnlyList<string>? ParseErrors = null, bool? IsSearchable = null)
{
    /// <summary>Stands for the store's default list in the CategorySlug column; no real slug can look like it.</summary>
    public const string DefaultSlug = "(default)";

    public string Label => FilterKey is null ? CategorySlug : $"{CategorySlug} › {FilterKey}";

    public bool SaysNothing => SortOrder is null && IsVisible is null && NameEn is null && NameAr is null
        && ShowWhenFilter is null && ShowWhenValues is null && IsSearchable is null && ClearFields is not { Count: > 0 };
}

/// <summary>A category's list after the import; null when it goes back to following another one.</summary>
public sealed record FilterListChange(Guid CategoryId, IReadOnlyList<CategoryFilterInput>? List);

public sealed record FilterListPlan(IReadOnlyList<CatalogImportPlanRow<ParsedFilterListRow>> Rows, IReadOnlyList<FilterListChange> Lists)
{
    public static FilterListPlan Empty { get; } = new([], []);
}

public sealed record CatalogFilterValue(string Value, string Label);

/// <summary>A filter a list can carry: one of the library, or the option groups that share a key.</summary>
public sealed record CatalogFilter(string Key, string Name, bool IsFromLibrary, bool IsActive, IReadOnlyList<CatalogFilterValue> Values)
{
    public static async Task<IReadOnlyList<CatalogFilter>> LoadAsync(ICatalogDbContext db, CancellationToken cancellationToken)
    {
        var library = (await db.FilterDefinitions.AsNoTracking().Include(d => d.Values).ToListAsync(cancellationToken))
            .OrderBy(d => d.SortOrder).ThenBy(d => d.NameEn, StringComparer.OrdinalIgnoreCase)
            .Select(d => new CatalogFilter(
                d.Key, d.NameEn, true, d.IsActive, d.Values.OrderBy(v => v.SortOrder).Select(v => new CatalogFilterValue(v.Value, v.LabelEn)).ToList()));
        var names = await db.ProductOptionGroups.AsNoTracking().GroupBy(g => g.Key)
            .Select(g => new { g.Key, Name = g.Max(x => x.DisplayName)! }).ToListAsync(cancellationToken);
        var values = (await db.ProductOptions.AsNoTracking()
                .Join(db.ProductOptionGroups.AsNoTracking(), o => o.OptionGroupId, g => g.Id, (o, g) => new { g.Key, o.Value, o.Label })
                .Distinct().ToListAsync(cancellationToken))
            .ToLookup(v => v.Key, v => new CatalogFilterValue(v.Value, v.Label), StringComparer.OrdinalIgnoreCase);
        return library
            .Concat(names.OrderBy(n => n.Key, StringComparer.OrdinalIgnoreCase)
                .Select(n => new CatalogFilter(n.Key, n.Name, false, true, values[n.Key].OrderBy(v => v.Label, StringComparer.OrdinalIgnoreCase).ToList())))
            .DistinctBy(f => f.Key, StringComparer.OrdinalIgnoreCase).ToList();
    }
}

/// <summary>
/// Works out every category's list after a Filter Lists file. A category that follows another list starts from the one it follows as
/// it will be after this same file, so parents and children can be edited together in any order.
/// </summary>
internal sealed class FilterListPlanner
{
    private const int NameMaxLength = 200;
    private const int ConditionMaxLength = 1000;
    private static readonly string[] Clearable = ["NameEN", "NameAR", "ShowWhen", "ShowWhenFilter", "ShowWhenValues"];

    private sealed record Category(Guid Id, string Slug, Guid? ParentId);

    /// <summary>A row on its way to a decision: what the filter was on the list, what it becomes, and why it cannot.</summary>
    private sealed class Line(ParsedFilterListRow row)
    {
        public ParsedFilterListRow Row => row;
        public List<string> Errors { get; } = [];
        public List<CatalogImportChange> Changes { get; } = [];
        public CatalogImportRowStatus Status { get; set; } = CatalogImportRowStatus.Duplicate;
        public CategoryFilterInput? Before { get; set; }
        public CategoryFilterInput? After { get; set; }
        public bool Leaves { get; set; }
        public bool HasKey => row.FilterKey is not null;
    }

    private readonly Dictionary<Guid, Category> _categories;
    private readonly CategoryFilterLists _stored;
    private readonly Dictionary<string, CatalogFilter> _filters;
    private readonly List<string> _warnings;
    private readonly List<Line> _lines;
    private readonly Dictionary<Guid, List<Line>> _byCategory = [];
    private readonly Dictionary<Guid, IReadOnlyList<CategoryFilterInput>?> _after = [];
    private readonly List<CatalogImportPlanRow<ParsedFilterListRow>> _dropped = [];
    private readonly List<FilterListChange> _lists = [];

    private FilterListPlanner(
        IReadOnlyList<ParsedFilterListRow> rows, IEnumerable<Category> categories, IReadOnlyList<CategoryFacetSetting> settings,
        IReadOnlyList<CatalogFilter> filters, List<string> warnings)
    {
        _categories = categories.ToDictionary(c => c.Id);
        _stored = new(settings, ParentOf);
        _filters = filters.ToDictionary(f => f.Key, StringComparer.OrdinalIgnoreCase);
        _warnings = warnings;
        _lines = rows.Select(r => new Line(r)).ToList();
    }

    public static async Task<FilterListPlan> PlanAsync(
        ICatalogDbContext db, IReadOnlyList<ParsedFilterListRow> rows, List<string> warnings, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return FilterListPlan.Empty;
        }

        return new FilterListPlanner(
            rows,
            await db.Categories.AsNoTracking().Select(c => new Category(c.Id, c.Slug, c.ParentId)).ToListAsync(cancellationToken),
            await db.CategoryFacetSettings.AsNoTracking().ToListAsync(cancellationToken),
            await CatalogFilter.LoadAsync(db, cancellationToken),
            warnings).Plan();
    }

    private Guid? ParentOf(Guid id) => _categories.GetValueOrDefault(id)?.ParentId;

    private string SlugOf(Guid id) => id == CategoryFacetSetting.DefaultCategoryId ? ParsedFilterListRow.DefaultSlug : _categories[id].Slug;

    private FilterListPlan Plan()
    {
        var idBySlug = _categories.Values.ToDictionary(c => c.Slug, c => c.Id, StringComparer.OrdinalIgnoreCase);
        idBySlug[ParsedFilterListRow.DefaultSlug] = CategoryFacetSetting.DefaultCategoryId;
        foreach (var line in _lines)
        {
            line.Errors.AddRange(line.Row.ParseErrors ?? []);
            if (string.IsNullOrWhiteSpace(line.Row.CategorySlug))
            {
                line.Errors.Add(Say($"CategorySlug is required ({ParsedFilterListRow.DefaultSlug} is the store's default list).", $"عمود CategorySlug مطلوب ({ParsedFilterListRow.DefaultSlug} هي القائمة الافتراضية للمتجر)."));
            }
            else if (!idBySlug.TryGetValue(line.Row.CategorySlug, out var id))
            {
                line.Errors.Add(Say($"No category has the slug '{line.Row.CategorySlug}'.", $"لا توجد فئة لها الـ slug «{line.Row.CategorySlug}»."));
            }
            else
            {
                (_byCategory.TryGetValue(id, out var lines) ? lines : _byCategory[id] = []).Add(line);
            }
        }

        foreach (var id in _byCategory.Keys)
        {
            ListAfter(id);
        }

        return new(
            [.. _lines.Select(l => new CatalogImportPlanRow<ParsedFilterListRow>(
                l.Row, l.Errors.Count > 0 ? CatalogImportRowStatus.Invalid : l.Status, null, l.Errors, [], l.Errors.Count > 0 ? [] : l.Changes)), .. _dropped],
            _lists);
    }

    /// <summary>The category's own list once the file is imported; null when it follows another.</summary>
    private IReadOnlyList<CategoryFilterInput>? ListAfter(Guid id)
    {
        if (!_after.TryGetValue(id, out var list))
        {
            _after[id] = _stored.Own(id); // a loop in the stored hierarchy ends here
            _after[id] = list = _byCategory.TryGetValue(id, out var lines) ? Build(id, lines) : _stored.Own(id);
        }

        return list;
    }

    /// <summary>Whose list a category without its own one follows, and that list; nobody's when nothing is set at all.</summary>
    private (Guid? Source, IReadOnlyList<CategoryFilterInput> List) FollowedAfter(Guid id)
    {
        var seen = new HashSet<Guid> { id };
        for (var current = id == CategoryFacetSetting.DefaultCategoryId ? null : ParentOf(id); current is { } parent && seen.Add(parent); current = ParentOf(parent))
        {
            if (ListAfter(parent) is { } list)
            {
                return (parent, list);
            }
        }

        return id != CategoryFacetSetting.DefaultCategoryId && ListAfter(CategoryFacetSetting.DefaultCategoryId) is { } standard
            ? (CategoryFacetSetting.DefaultCategoryId, standard)
            : (null, []);
    }

    private IReadOnlyList<CategoryFilterInput>? Build(Guid id, List<Line> lines)
    {
        var own = _stored.Own(id);
        var (source, followed) = FollowedAfter(id);
        var start = own ?? followed;
        CheckTogether(id, lines);

        if (lines.Find(l => l.Row.Operation == FilterListOperation.Inherit) is { } inherit)
        {
            if (inherit.Errors.Count == 0 && own is not null)
            {
                inherit.Status = CatalogImportRowStatus.Updated;
                inherit.Changes.Add(new("FilterList", Describe(own, null, true), Describe(followed, source, false)));
                WarnFollowers(id);
                _lists.Add(new(id, null));
            }

            return lines.TrueForAll(l => l.Errors.Count == 0) ? null : own;
        }

        var replaces = lines.Exists(l => l.Row.Operation == FilterListOperation.Replace);
        foreach (var line in lines.Where(l => l.HasKey && l.Errors.Count == 0))
        {
            line.Before = start.FirstOrDefault(i => Same(i.GroupKey, line.Row.FilterKey));
            Decide(id, line, start.Count == 0);
        }

        var asked = lines.Where(l => l.HasKey && l.Errors.Count == 0).ToList();
        if (asked.Count == 0)
        {
            return own;
        }

        var list = replaces ? Replaced(asked) : Merged(start, asked);
        if (list.Count == 0)
        {
            asked[0].Errors.Add(
                Say($"This would leave '{SlugOf(id)}' without filters, and a category without a list follows its parent's. Hide the filters instead (Exclude), or use Inherit.", $"سيترك هذا «{SlugOf(id)}» بلا فلاتر، والفئة التي ليست لها قائمة تتبع قائمة الفئة الأم. أخفِ الفلاتر بدلًا من ذلك (Exclude)، أو استخدم Inherit."));
            return own;
        }

        foreach (var (item, needs, problem) in Problems(list).ExceptBy(Problems(start).Select(p => p.Problem), p => p.Problem))
        {
            (asked.Find(l => Same(l.Row.FilterKey, item) && l.Before != l.After) ?? asked.Find(l => Same(l.Row.FilterKey, needs)) ?? asked[0]).Errors.Add(problem);
        }

        // A category that follows another list goes on following it while the file says nothing different, except when asked for the whole list.
        if (Equal(start, list) && !(replaces && own is null))
        {
            return own;
        }

        Report(id, asked, start, list, own is not null, source, replaces);
        _lists.Add(new(id, list));
        return list;
    }

    /// <summary>What the rows of one category may not say side by side, and what a row may not say at all.</summary>
    private void CheckTogether(Guid id, List<Line> lines)
    {
        var inherits = lines.Exists(l => l.Row.Operation == FilterListOperation.Inherit);
        var replaces = lines.Exists(l => l.Row.Operation == FilterListOperation.Replace);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inheritSeen = false;
        foreach (var line in lines)
        {
            var row = line.Row;
            if (row.Operation == FilterListOperation.Inherit)
            {
                if (id == CategoryFacetSetting.DefaultCategoryId)
                {
                    line.Errors.Add(Say("The store's default list has nothing to inherit from.", "القائمة الافتراضية للمتجر ليس لها ما ترث منه."));
                }
                else if (line.HasKey)
                {
                    line.Errors.Add(Say("Inherit is for the whole category: put it on one row of its own, with FilterKey blank.", "العملية Inherit للفئة كلها: ضعها في صف وحدها واترك FilterKey فارغًا."));
                }
                else if (inheritSeen)
                {
                    line.Errors.Add(Say($"'{SlugOf(id)}' has Inherit more than once in the file.", $"العملية Inherit مكررة للفئة «{SlugOf(id)}» في الملف."));
                }

                inheritSeen = true;
                continue;
            }

            if (!line.HasKey)
            {
                if (row.Operation != FilterListOperation.Set || !row.SaysNothing)
                {
                    line.Errors.Add(Say("FilterKey is required to change a filter.", "عمود FilterKey مطلوب لتغيير فلتر."));
                }

                continue;
            }

            if (inherits)
            {
                line.Errors.Add(Say($"Another row says Inherit for '{SlugOf(id)}', so it cannot have filters of its own in the same file.", $"يوجد صف آخر به Inherit للفئة «{SlugOf(id)}»، لذلك لا يمكن أن تكون لها فلاتر خاصة في نفس الملف."));
            }
            else if (replaces && row.Operation != FilterListOperation.Replace)
            {
                line.Errors.Add(Say($"Another row says Replace for '{SlugOf(id)}': every row of a replaced list must say Replace.", $"يوجد صف آخر به Replace للفئة «{SlugOf(id)}»: يجب أن تكون كل صفوف القائمة المستبدلة Replace."));
            }

            if (!seen.Add(row.FilterKey!))
            {
                line.Errors.Add(Say($"'{row.FilterKey}' appears more than once for '{SlugOf(id)}' in the file.", $"«{row.FilterKey}» مكرر للفئة «{SlugOf(id)}» في الملف."));
            }
        }
    }

    private void Decide(Guid id, Line line, bool showsEverything)
    {
        var row = line.Row;
        var before = line.Before;
        if (before is null && !_filters.ContainsKey(row.FilterKey!))
        {
            var named = _filters.Values.Where(f => Same(f.Name, row.FilterKey)).ToList();
            line.Errors.Add(Say($"No filter has the key '{row.FilterKey}'.", $"لا يوجد فلتر بالمفتاح «{row.FilterKey}».") + (named.Count == 1 ? Say($" '{named[0].Name}' has the key '{named[0].Key}'.", $" الفلتر «{named[0].Name}» مفتاحه «{named[0].Key}».") : string.Empty));
            return;
        }

        if (row.Operation is FilterListOperation.Remove or FilterListOperation.Exclude)
        {
            if (row.Operation == FilterListOperation.Exclude && row.IsVisible == true)
            {
                line.Errors.Add(Say("Exclude hides the filter, but Visible says yes.", "العملية Exclude تخفي الفلتر، لكن عمود Visible مكتوب به yes."));
            }
            else if (before is null && showsEverything)
            {
                line.Errors.Add(Say($"'{SlugOf(id)}' has no list, so it shows every filter. Give it the filters it should have first.", $"الفئة «{SlugOf(id)}» ليست لها قائمة، لذلك تعرض كل الفلاتر. حدد فلاترها أولًا."));
            }

            line.Leaves = row.Operation == FilterListOperation.Remove;
            line.After = line.Leaves || before is null ? null : before with { IsVisible = false };
            return;
        }

        if (before is null && _filters[row.FilterKey!] is { IsActive: false } off)
        {
            _warnings.Add(Say($"'{off.Name}' is switched off in the filter library, so customers will not see it on '{SlugOf(id)}'.", $"الفلتر «{off.Name}» متوقف في مكتبة الفلاتر، لذلك لن يراه العملاء في «{SlugOf(id)}»."));
        }

        foreach (var (column, name) in new[] { ("NameEN", row.NameEn), ("NameAR", row.NameAr) })
        {
            if (name?.Length > NameMaxLength)
            {
                line.Errors.Add(Say($"{column} is longer than {NameMaxLength} characters.", $"عمود {column} أطول من {NameMaxLength} حرف."));
            }
        }

        if ((row.ClearFields ?? []).Where(f => !Clearable.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList() is { Count: > 0 } unknown)
        {
            line.Errors.Add(Say($"ClearFields can name NameEN, NameAR and ShowWhen, not {string.Join(", ", unknown)}.", $"عمود ClearFields يقبل NameEN وNameAR وShowWhen فقط، وليس {string.Join(", ", unknown)}."));
        }

        var current = before ?? new CategoryFilterInput(_filters[row.FilterKey!].Key, null, null, true);
        var (needs, values) = Condition(line, current);
        line.After = current with
        {
            DisplayNameEn = row.NameEn ?? (CatalogImportText.Names(row.ClearFields, "NameEN") ? null : current.DisplayNameEn),
            DisplayNameAr = row.NameAr ?? (CatalogImportText.Names(row.ClearFields, "NameAR") ? null : current.DisplayNameAr),
            IsVisible = row.IsVisible ?? current.IsVisible,
            DependsOnGroupKey = needs,
            DependsOnValues = values,
            IsSearchable = row.IsSearchable ?? current.IsSearchable,
        };
    }

    private (string? Needs, IReadOnlyList<string>? Values) Condition(Line line, CategoryFilterInput current)
    {
        var row = line.Row;
        if (row.ShowWhenFilter is null && row.ShowWhenValues is null)
        {
            return CatalogImportText.Names(row.ClearFields, "ShowWhen", "ShowWhenFilter", "ShowWhenValues") ? (null, null) : (current.DependsOnGroupKey, current.DependsOnValues);
        }

        var needs = row.ShowWhenFilter ?? current.DependsOnGroupKey;
        var values = row.ShowWhenValues ?? (Same(needs, current.DependsOnGroupKey) ? current.DependsOnValues : null);
        if (needs is not null && Same(needs, current.DependsOnGroupKey) && SameValues(values, current.DependsOnValues))
        {
            return (current.DependsOnGroupKey, current.DependsOnValues); // as stored, even if its filter or values are gone by now
        }

        if (needs is null || values is not { Count: > 0 })
        {
            line.Errors.Add(needs is null ? Say("ShowWhenValues needs the filter they belong to in ShowWhenFilter.", "عمود ShowWhenValues يحتاج الفلتر التابع له في ShowWhenFilter.") : Say("ShowWhenFilter needs the values that show this filter in ShowWhenValues.", "عمود ShowWhenFilter يحتاج القيم التي تُظهر هذا الفلتر في ShowWhenValues."));
        }
        else if (Same(needs, row.FilterKey))
        {
            line.Errors.Add(Say("ShowWhenFilter: a filter cannot wait for itself.", "عمود ShowWhenFilter: لا يمكن أن ينتظر الفلتر نفسه."));
        }
        else if (!_filters.TryGetValue(needs, out var parent))
        {
            line.Errors.Add(Say($"ShowWhenFilter: no filter has the key '{needs}'.", $"عمود ShowWhenFilter: لا يوجد فلتر بالمفتاح «{needs}»."));
        }
        else
        {
            var found = new List<string>();
            foreach (var text in values)
            {
                var value = parent.Values.FirstOrDefault(v => Same(v.Value, text))?.Value;
                var labelled = value is null ? parent.Values.Where(v => Same(v.Label, text)).Select(v => v.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList() : [];
                if (value is null && labelled.Count != 1)
                {
                    line.Errors.Add(labelled.Count == 0
                        ? Say($"ShowWhenValues: '{text}' is not a value of '{parent.Key}'. Separate several values with |.", $"عمود ShowWhenValues: «{text}» ليست قيمة في «{parent.Key}». افصل بين القيم بعلامة |.")
                        : Say($"ShowWhenValues: '{text}' is the label of several values of '{parent.Key}' ({string.Join(", ", labelled)}). Use one of those.", $"عمود ShowWhenValues: «{text}» اسم لأكثر من قيمة في «{parent.Key}» ({string.Join(", ", labelled)}). استخدم واحدة منها."));
                    continue;
                }

                found.Add(value ?? labelled[0]);
            }

            found = found.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (JsonSerializer.Serialize(found).Length > ConditionMaxLength)
            {
                line.Errors.Add(Say("ShowWhenValues has too many values.", "عمود ShowWhenValues به قيم أكثر من المسموح."));
            }

            return (parent.Key, found);
        }

        return (current.DependsOnGroupKey, current.DependsOnValues);
    }

    /// <summary>The list with the rows' changes in it. A row whose number differs from the filter's place now takes that place; the others keep their order.</summary>
    private static List<CategoryFilterInput> Merged(IReadOnlyList<CategoryFilterInput> start, List<Line> asked)
    {
        var byKey = asked.ToDictionary(l => l.Row.FilterKey!, StringComparer.OrdinalIgnoreCase);
        var list = new List<CategoryFilterInput>();
        var moved = new List<(int Place, CategoryFilterInput Item)>();
        for (var i = 0; i < start.Count; i++)
        {
            var line = byKey.GetValueOrDefault(start[i].GroupKey);
            if (line?.Leaves == true)
            {
                continue;
            }

            var item = line?.After ?? start[i];
            if (line?.Row.SortOrder is { } place && place != i + 1)
            {
                moved.Add((place, item));
            }
            else
            {
                list.Add(item);
            }
        }

        foreach (var line in asked.Where(l => l.Before is null && l.After is not null))
        {
            moved.Add((line.Row.SortOrder ?? int.MaxValue, line.After!));
        }

        var last = -1;
        foreach (var (place, item) in moved.OrderBy(m => m.Place))
        {
            last = Math.Min(list.Count, Math.Max(place - 1, last + 1));
            list.Insert(last, item);
        }

        return list;
    }

    private static List<CategoryFilterInput> Replaced(List<Line> asked) =>
        asked.Where(l => l.After is not null).OrderBy(l => l.Row.SortOrder ?? int.MaxValue).Select(l => l.After!).ToList();

    /// <summary>Filters a customer could never open: what they wait for is not there, is hidden, or waits for them.</summary>
    private static List<(string Item, string Needs, string Problem)> Problems(IReadOnlyList<CategoryFilterInput> list)
    {
        var byKey = list.DistinctBy(i => i.GroupKey, StringComparer.OrdinalIgnoreCase).ToDictionary(i => i.GroupKey, StringComparer.OrdinalIgnoreCase);
        var result = new List<(string, string, string)>();
        foreach (var item in list.Where(i => i.IsVisible && i.DependsOnGroupKey is not null))
        {
            var needs = item.DependsOnGroupKey!;
            if (!byKey.TryGetValue(needs, out var parent) || !parent.IsVisible)
            {
                result.Add((item.GroupKey, needs, Say($"'{item.GroupKey}' is shown only after '{needs}', which is {(parent is null ? "not on this list" : "hidden on this list")}.", $"«{item.GroupKey}» لا يظهر إلا بعد «{needs}»، و«{needs}» {(parent is null ? "ليس في هذه القائمة" : "مخفي في هذه القائمة")}.")));
                continue;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var current = parent; current?.DependsOnGroupKey is { } next && seen.Add(current.GroupKey); current = byKey.GetValueOrDefault(next))
            {
                if (Same(next, item.GroupKey))
                {
                    result.Add((item.GroupKey, needs, Say($"'{item.GroupKey}' and '{needs}' wait for each other, so neither could ever be shown.", $"«{item.GroupKey}» و«{needs}» ينتظر كل منهما الآخر، لذلك لن يظهر أي منهما.")));
                    break;
                }
            }
        }

        return result;
    }

    private void Report(
        Guid id, List<Line> asked, IReadOnlyList<CategoryFilterInput> start, List<CategoryFilterInput> list, bool hadOwn, Guid? source, bool replaces)
    {
        static int? Place(IReadOnlyList<CategoryFilterInput> items, string key)
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (Same(items[i].GroupKey, key))
                {
                    return i + 1;
                }
            }

            return null;
        }

        static string? When(CategoryFilterInput? item) =>
            item?.DependsOnGroupKey is { } needs ? $"{needs} = {string.Join('|', item.DependsOnValues ?? [])}" : null;
        static string? Shown(CategoryFilterInput? item) => item is null ? null : item.IsVisible ? "yes" : "no";
        static string Search(CategoryFilterInput? item) => item?.IsSearchable == true ? "yes" : "no";

        foreach (var line in asked)
        {
            void Changed(string field, string? before, string? after)
            {
                if (before != after)
                {
                    line.Changes.Add(new(field, before, after));
                }
            }

            if (line.After is null)
            {
                line.Status = line.Before is null ? CatalogImportRowStatus.Duplicate : CatalogImportRowStatus.Removed;
                continue;
            }

            var key = line.Row.FilterKey!;
            if (line.Before is null || line.Row.SortOrder is not null)
            {
                Changed("SortOrder", Place(start, key)?.ToString(), Place(list, key)?.ToString());
            }

            Changed("Visible", Shown(line.Before), Shown(line.After));
            Changed("NameEN", line.Before?.DisplayNameEn, line.After.DisplayNameEn);
            Changed("NameAR", line.Before?.DisplayNameAr, line.After.DisplayNameAr);
            Changed("ShowWhen", When(line.Before), When(line.After));
            Changed("SearchBox", Search(line.Before), Search(line.After));
            line.Status = line.Before is null ? CatalogImportRowStatus.New : line.Changes.Count > 0 ? CatalogImportRowStatus.Updated : CatalogImportRowStatus.Duplicate;
        }

        var carrier = asked.Find(l => l.Status != CatalogImportRowStatus.Duplicate) ?? asked[0];
        var (before, after) = (Describe(start, source, hadOwn), Describe(list, null, true));
        if (before != after)
        {
            carrier.Changes.Add(new("FilterList", before, after) { Stamp = $"{Plain(start)}|{source}|{hadOwn}>{Plain(list)}" });
            carrier.Status = carrier.Status == CatalogImportRowStatus.Duplicate ? CatalogImportRowStatus.Updated : carrier.Status;
        }

        if (replaces)
        {
            _dropped.AddRange(start.Where(i => Place(list, i.GroupKey) is null).Select(i => new CatalogImportPlanRow<ParsedFilterListRow>(
                new(asked[0].Row.RowNumber, SlugOf(id), i.GroupKey, FilterListOperation.Remove), CatalogImportRowStatus.Removed, null, [], [], [])));
        }

        if (start.Count == 0)
        {
            _warnings.Add(id == CategoryFacetSetting.DefaultCategoryId
                ? Say("Until now there was no default list, so categories without a list of their own showed every filter. After this import they show only the filters on the default list.", "لم تكن هناك قائمة افتراضية، لذلك كانت الفئات التي ليست لها قائمة تعرض كل الفلاتر. بعد هذا الاستيراد ستعرض فلاتر القائمة الافتراضية فقط.")
                : Say($"'{SlugOf(id)}' had no list to follow, so it showed every filter. After this import it shows only the ones on its list.", $"لم تكن للفئة «{SlugOf(id)}» قائمة تتبعها، لذلك كانت تعرض كل الفلاتر. بعد هذا الاستيراد ستعرض فلاتر قائمتها فقط."));
        }

        WarnFollowers(id);
    }

    private void WarnFollowers(Guid id)
    {
        var followers = _categories.Values.Count(c => c.Id != id && _stored.Own(c.Id) is null && _stored.SourceFor(c.Id) == id && !_byCategory.ContainsKey(c.Id));
        if (followers > 0)
        {
            _warnings.Add(Say($"{followers} {(followers == 1 ? "category follows" : "categories follow")} the list of '{SlugOf(id)}' and will change with it.", $"عدد الفئات التي تتبع قائمة «{SlugOf(id)}» وستتغير معها: {followers}."));
        }
    }

    private string Describe(IReadOnlyList<CategoryFilterInput> list, Guid? source, bool own) =>
        list.Count == 0 ? Say("Not set: every filter is shown", "غير محددة: تظهر كل الفلاتر")
            : $"{(own ? Say("Own", "قائمة خاصة") : Say($"Inherited from {SlugOf(source!.Value)}", $"موروثة من {SlugOf(source!.Value)}"))}: {string.Join("; ", list.Select(i => i.IsVisible ? i.GroupKey : $"{i.GroupKey} ({Say("hidden", "مخفي")})"))}";

    /// <summary>The same list without a word in any language, for the plan's stamp.</summary>
    private static string Plain(IReadOnlyList<CategoryFilterInput> list) => string.Join(';', list.Select(i => $"{i.GroupKey}{(i.IsVisible ? "" : "-")}"));

    private static bool Equal(IReadOnlyList<CategoryFilterInput> a, IReadOnlyList<CategoryFilterInput> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First with { DependsOnValues = null } == p.Second with { DependsOnValues = null }
            && SameValues(p.First.DependsOnValues, p.Second.DependsOnValues));

    private static bool SameValues(IReadOnlyList<string>? a, IReadOnlyList<string>? b) =>
        (a ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(b ?? []);

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
