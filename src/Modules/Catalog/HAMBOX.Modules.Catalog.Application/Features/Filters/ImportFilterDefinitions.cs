using HAMBOX.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.ImportExport;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Catalog.Application.Features.Filters;

/// <summary>
/// Creates / updates filters and their values from a library sheet. It never deletes a filter or a value, and a blank cell keeps
/// what is there; "(none)" empties an Arabic name or label, or the list of categories.
/// </summary>
public sealed record ImportFilterDefinitionsCommand(FilterSheet Sheet, string FileName, string FileHash, bool Apply, string? Fingerprint = null)
    : IRequest<Result<FilterImportPreviewDto>>;

internal sealed class ImportFilterDefinitionsCommandHandler(ICatalogDbContext db, ICurrentUserService currentUser)
    : IRequestHandler<ImportFilterDefinitionsCommand, Result<FilterImportPreviewDto>>
{
    private const int MaxChangesShown = 300;
    private const int MaxNameLength = 200;
    private const int MaxCategories = 100;

    public async Task<Result<FilterImportPreviewDto>> Handle(ImportFilterDefinitionsCommand request, CancellationToken cancellationToken)
    {
        var errors = new List<FilterImportIssue>();
        var warnings = new List<FilterImportIssue>();
        var changes = new List<(int Row, FilterImportChange Change)>();
        var rows = request.Sheet.Rows;
        var header = request.Sheet.Header.Select(SheetText.Norm).ToList();
        string Cell(int row, string name) => header.IndexOf(name.ToLowerInvariant()) is >= 0 and var i && i < rows[row].Count ? rows[row][i].Trim() : string.Empty;
        if (!header.Contains("filterkey") && !header.Contains("filtername"))
        {
            errors.Add(new FilterImportIssue(1, Say("The sheet needs a FilterKey (or FilterName) column.", "يحتاج الشيت عمود FilterKey (أو FilterName).")));
            return Result.Success(new FilterImportPreviewDto(rows.Count, 0, 0, 0, errors, warnings, [], [], false, null));
        }

        var known = await db.FilterDefinitions.Include(d => d.Values).ToListAsync(cancellationToken);
        var optionGroupKeys = (await db.ProductOptionGroups.AsNoTracking().Select(g => g.Key).Distinct().ToListAsync(cancellationToken)).ToHashSet();
        var categories = await db.Categories.AsNoTracking().Select(c => new { c.Id, c.Slug }).ToListAsync(cancellationToken);
        var slugById = categories.ToDictionary(c => c.Id, c => c.Slug);
        var idBySlug = categories.ToDictionary(c => c.Slug, c => c.Id, StringComparer.OrdinalIgnoreCase);

        // ---------- the rows of each filter ----------
        var groups = new Dictionary<string, List<int>>();
        for (var r = 0; r < rows.Count; r++)
        {
            var (keyText, name) = (Cell(r, "FilterKey"), Cell(r, "FilterName"));
            var named = keyText.Length == 0 ? known.Where(d => d.NameEn.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList() : [];
            var key = named.Count == 1 ? named[0].Key : FilterDefinition.NormalizeKey(keyText.Length > 0 ? keyText : name);
            if (key.Length == 0 || named.Count > 1)
            {
                errors.Add(new FilterImportIssue(request.Sheet.NumberOf(r), key.Length == 0
                    ? Say("The row has no filter key or name.", "الصف ليس به مفتاح فلتر ولا اسمه.")
                    : Say($"{named.Count} filters are named “{name}”. Fill in FilterKey: {string.Join(", ", named.Select(d => d.Key))}.", $"يوجد {named.Count} فلاتر بالاسم «{name}». اكتب FilterKey: {string.Join(", ", named.Select(d => d.Key))}.")));
                continue;
            }

            if (!groups.TryGetValue(key, out var list))
            {
                groups[key] = list = [];
            }

            list.Add(r);
        }

        // ---------- what they change ----------
        var apply = new List<Action>();
        var created = 0;
        var updated = 0;
        var valuesAdded = 0;
        var nextSort = known.Count == 0 ? 0 : known.Max(d => d.SortOrder) + 1;
        foreach (var (key, group) in groups)
        {
            var filter = known.FirstOrDefault(d => d.Key == key);
            var before = changes.Count;
            var settings = new Settings(filter?.NameEn ?? string.Empty, filter?.NameAr, filter?.IsMultiSelect ?? true, filter?.IsActive ?? true,
                filter?.ShowWhenEmpty ?? false, filter?.DefaultExpanded ?? true, filter?.SortOrder ?? nextSort, filter?.GetScopeCategoryIds() ?? []);
            if (filter is null && optionGroupKeys.Contains(key))
            {
                errors.Add(new FilterImportIssue(request.Sheet.NumberOf(group[0]), Say($"“{key}” is already the key of a product option group.", $"«{key}» مستخدم بالفعل كمفتاح لمجموعة خيارات منتجات.")));
                continue;
            }

            void Change(int row, string field, string? old, string? now, string? valueKey = null) =>
                changes.Add((request.Sheet.NumberOf(row), new FilterImportChange(Guid.Empty, settings.NameEn, key, old ?? string.Empty, now ?? string.Empty) { Field = field, ValueKey = valueKey }));

            // A filter's settings may be repeated on each of its rows, as our export does: the ones that differ from today's count.
            void Setting(string field, string? current, Func<string, string?> read, Action<string> set)
            {
                var stated = group.Select(r => (Row: r, Text: Cell(r, field))).Where(x => x.Text.Length > 0)
                    .Select(x => (x.Row, Value: read(x.Text) ?? Refuse(x.Row, field, x.Text))).Where(x => x.Value is not null && x.Value != (current ?? string.Empty))
                    .DistinctBy(x => x.Value).ToList();
                if (stated.Count > 1)
                {
                    errors.Add(new FilterImportIssue(request.Sheet.NumberOf(stated[1].Row), Say($"{field} of “{key}” is given more than once with different values.", $"عمود {field} للفلتر «{key}» مكتوب أكثر من مرة بقيم مختلفة.")));
                }
                else if (stated.Count == 1)
                {
                    Change(stated[0].Row, field, current, stated[0].Value);
                    set(stated[0].Value!);
                }
            }

            var isNew = filter is null;
            if (isNew)
            {
                created++;
            }

            Setting("FilterName", filter?.NameEn, Name, v => settings = settings with { NameEn = v });
            Setting("FilterNameAr", filter?.NameAr, Optional, v => settings = settings with { NameAr = v.Length == 0 ? null : v });
            Setting("MultiSelect", Yes(filter?.IsMultiSelect), Flag, v => settings = settings with { Multi = v == "yes" });
            Setting("Active", Yes(filter?.IsActive), Flag, v => settings = settings with { Active = v == "yes" });
            Setting("ShowWhenEmpty", Yes(filter?.ShowWhenEmpty), Flag, v => settings = settings with { ShowWhenEmpty = v == "yes" });
            Setting("DefaultExpanded", Yes(filter?.DefaultExpanded), Flag, v => settings = settings with { Expanded = v == "yes" });
            Setting("FilterSort", filter?.SortOrder.ToString(), Number, v => settings = settings with { Sort = int.Parse(v) });
            Setting("OnlyInCategories", Slugs(settings.Categories), text => Categories(text, group[0]), v =>
                settings = settings with { Categories = v.Length == 0 ? [] : v.Split('|').Select(s => idBySlug[s]).ToList() });
            if (settings.NameEn.Length == 0)
            {
                errors.Add(new FilterImportIssue(request.Sheet.NumberOf(group[0]), Say($"The new filter “{key}” needs a FilterName.", $"الفلتر الجديد «{key}» يحتاج FilterName.")));
            }

            if (filter is { IsMultiSelect: true } && !settings.Multi && await CarriesSeveralAsync(filter.Id, cancellationToken))
            {
                warnings.Add(new FilterImportIssue(request.Sheet.NumberOf(group[0]), Say($"“{settings.NameEn}” will take one value, but some products or variants have several. They keep them until they are edited.", $"سيقبل الفلتر «{settings.NameEn}» قيمة واحدة، لكن بعض المنتجات أو الخيارات لها عدة قيم. ستبقى كما هي حتى تُعدَّل.")));
            }

            // ---------- its values ----------
            var seen = new HashSet<string>();
            var valueActions = new List<Action<FilterDefinition>>();
            var nextValueSort = filter is null || filter.Values.Count == 0 ? 0 : filter.Values.Max(v => v.SortOrder) + 1;
            foreach (var r in group)
            {
                var (label, valueText) = (Cell(r, "ValueLabel"), Cell(r, "ValueKey"));
                var (labelAr, active, sort) = (Read(r, "ValueLabelAr", Optional), Read(r, "ValueActive", Flag), Read(r, "ValueSort", Number));
                if (label.Length == 0 && valueText.Length == 0)
                {
                    if ((labelAr ?? active ?? sort) is not null)
                    {
                        errors.Add(new FilterImportIssue(request.Sheet.NumberOf(r), Say("The row sets something for a value without saying which: fill in ValueKey.", "الصف يغيّر قيمة دون تحديدها: اكتب ValueKey.")));
                    }

                    continue;
                }

                var labelled = valueText.Length > 0 || filter is null ? [] : filter.Values.Where(v => v.LabelEn.Equals(label, StringComparison.OrdinalIgnoreCase)).ToList();
                var valueKey = labelled.Count == 1 ? labelled[0].Value : FilterDefinition.NormalizeKey(valueText.Length > 0 ? valueText : label);
                var value = filter?.Values.FirstOrDefault(v => v.Value == valueKey);
                if (labelled.Count > 1 || valueKey.Length == 0 || (valueText.Length == 0 && labelled.Count == 0 && value is not null && SheetText.Loose(value.LabelEn) != SheetText.Loose(label)))
                {
                    errors.Add(new FilterImportIssue(request.Sheet.NumberOf(r), valueKey.Length == 0
                        ? Say($"“{(valueText.Length > 0 ? valueText : label)}” can't be a key. Fill in ValueKey with letters or numbers.", $"«{(valueText.Length > 0 ? valueText : label)}» لا يصلح كمفتاح. اكتب ValueKey بحروف إنجليزية أو أرقام.")
                        : Say($"It is not clear which value “{label}” is. Fill in ValueKey.", $"غير واضح أي قيمة هي «{label}». اكتب ValueKey.")));
                    continue;
                }

                if (!seen.Add(valueKey))
                {
                    errors.Add(new FilterImportIssue(request.Sheet.NumberOf(r), Say($"The value “{valueKey}” of “{key}” appears more than once in the sheet.", $"القيمة «{valueKey}» للفلتر «{key}» مكررة في الشيت.")));
                    continue;
                }

                if (label.Length > MaxNameLength)
                {
                    Refuse(r, "ValueLabel", label);
                    continue;
                }

                if (value is null)
                {
                    if (label.Length == 0)
                    {
                        errors.Add(new FilterImportIssue(request.Sheet.NumberOf(r), Say($"The new value “{valueText}” needs a ValueLabel.", $"القيمة الجديدة «{valueText}» تحتاج ValueLabel.")));
                        continue;
                    }

                    valuesAdded++;
                    var order = sort is null ? nextValueSort++ : int.Parse(sort);
                    Change(r, "ValueLabel", null, label, valueKey);
                    valueActions.Add(target =>
                    {
                        var added = target.AddValue(valueKey, label, labelAr, order);
                        added.Update(label, labelAr, order, active != "no");
                        db.FilterValues.Add(added);
                    });
                    continue;
                }

                void Compare(string field, string? old, string? now)
                {
                    if (now is not null && now != (old ?? string.Empty))
                    {
                        Change(r, field, old, now, valueKey);
                    }
                }

                var count = changes.Count;
                Compare("ValueLabel", value.LabelEn, label.Length == 0 ? null : label);
                Compare("ValueLabelAr", value.LabelAr, labelAr);
                Compare("ValueSort", value.SortOrder.ToString(), sort);
                Compare("ValueActive", Yes(value.IsActive), active);
                if (changes.Count > count)
                {
                    valueActions.Add(_ => value.Update(
                        label.Length == 0 ? value.LabelEn : label, labelAr ?? value.LabelAr, sort is null ? value.SortOrder : int.Parse(sort),
                        active is null ? value.IsActive : active == "yes"));
                }
            }

            if (changes.Count == before)
            {
                continue;
            }

            updated += isNew ? 0 : 1;
            nextSort = isNew ? Math.Max(nextSort, settings.Sort) + 1 : nextSort;
            apply.Add(() =>
            {
                var target = filter ?? FilterDefinition.Create(key, settings.NameEn, settings.NameAr);
                if (isNew)
                {
                    db.FilterDefinitions.Add(target);
                }

                target.Update(settings.NameEn, settings.NameAr, settings.Multi, settings.Active, settings.ShowWhenEmpty, settings.Expanded, settings.Categories.ToList(), currentUser.UserId);
                target.SetSortOrder(settings.Sort);
                valueActions.ForEach(action => action(target));
            });
        }

        var fingerprint = SheetText.Fingerprint(changes.Select(c => $"{c.Change.FilterKey}|{c.Change.ValueKey}|{c.Change.Field}|{c.Change.OldValues}|{c.Change.NewValues}"));
        if (request.Apply && request.Fingerprint is { Length: > 0 } previewed && previewed != fingerprint && errors.Count == 0)
        {
            errors.Add(new FilterImportIssue(0, Say("Something this sheet touches was changed after the preview. Preview it again before applying.", "تغيّر شيء مما يعدّله هذا الشيت بعد المعاينة. افحصه مرة أخرى قبل التطبيق.")));
        }

        FilterImportLog? log = null;
        if (request.Apply && errors.Count == 0 && changes.Count > 0)
        {
            apply.ForEach(action => action());
            log = FilterImportLog.Create("Definitions", "Upsert", request.FileName, request.FileHash, rows.Count, created + updated, "[]", currentUser.UserId);
            db.FilterImportLogs.Add(log);
            await db.SaveChangesAsync(cancellationToken);
        }

        var touched = changes.Select(c => c.Row).Concat(errors.Select(e => e.Row)).ToHashSet();
        return Result.Success(new FilterImportPreviewDto(
            rows.Count, 0, valuesAdded, 0, errors.OrderBy(e => e.Row).ToList(), warnings, changes.Take(MaxChangesShown).Select(c => c.Change).ToList(), [], log is not null, log?.Id)
        {
            FiltersToCreate = created,
            FiltersToUpdate = updated,
            UnchangedRows = Enumerable.Range(0, rows.Count).Select(request.Sheet.NumberOf).Count(n => !touched.Contains(n)),
            TotalChanges = changes.Count,
            Fingerprint = fingerprint,
        });

        // ---------- cells ----------
        string? Refuse(int row, string field, string text)
        {
            var rule = field switch
            {
                "FilterSort" or "ValueSort" => Say("a whole number of 0 or more", "رقمًا صحيحًا من 0 فأكثر"),
                "FilterName" or "FilterNameAr" or "ValueLabel" or "ValueLabelAr" => Say($"at most {MaxNameLength} characters", $"{MaxNameLength} حرف على الأكثر"),
                "OnlyInCategories" => Say($"category slugs that exist (at most {MaxCategories}), separated by |", $"قائمة slug لفئات موجودة (بحد أقصى {MaxCategories}) تفصل بينها علامة |"),
                _ => Say("yes or no", "yes أو no"),
            };
            if (field != "OnlyInCategories") // each unknown category has said so by its name
            {
                errors.Add(new FilterImportIssue(request.Sheet.NumberOf(row), Say($"{field} must be {rule}, not “{(text.Length > 60 ? text[..60] + "…" : text)}”.", $"يجب أن يكون {field} {rule}، وليس «{(text.Length > 60 ? text[..60] + "…" : text)}».")));
            }

            return null;
        }

        string? Read(int row, string field, Func<string, string?> read) =>
            Cell(row, field) is { Length: > 0 } text ? read(text) ?? Refuse(row, field, text) : null;

        string Slugs(IEnumerable<Guid> ids) => string.Join('|', ids.Select(id => slugById.GetValueOrDefault(id)).Where(s => s is not null).Order(StringComparer.Ordinal));

        string? Categories(string text, int row)
        {
            if (FilterSheetWords.IsNone(text))
            {
                return string.Empty;
            }

            var slugs = text.Split(['|', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var unknown = slugs.Where(s => !idBySlug.ContainsKey(s)).ToList();
            if (unknown.Count > 0 || slugs.Count > MaxCategories)
            {
                errors.Add(new FilterImportIssue(request.Sheet.NumberOf(row), unknown.Count > 0
                    ? Say($"OnlyInCategories: no category has the slug {string.Join(", ", unknown.Select(s => $"“{s}”"))}.", $"عمود OnlyInCategories: لا توجد فئة لها الـ slug {string.Join(", ", unknown.Select(s => $"«{s}»"))}.")
                    : Say($"OnlyInCategories takes at most {MaxCategories} categories.", $"عمود OnlyInCategories يقبل {MaxCategories} فئة على الأكثر.")));
                return null;
            }

            return Slugs(slugs.Select(s => idBySlug[s]));
        }
    }

    private sealed record Settings(
        string NameEn, string? NameAr, bool Multi, bool Active, bool ShowWhenEmpty, bool Expanded, int Sort, IReadOnlyList<Guid> Categories);

    private static string? Yes(bool? value) => value is { } known ? ExportFilterDefinitionsQueryHandler.Yes(known) : null;

    private static string? Name(string text) => text.Length <= MaxNameLength ? text : null;

    private static string? Optional(string text) => FilterSheetWords.IsNone(text) ? string.Empty : Name(text);

    private static string? Flag(string text) => Yes(CatalogImportText.YesNo(text));

    private static string? Number(string text) => int.TryParse(text, out var number) && number >= 0 ? number.ToString() : null;

    private async Task<bool> CarriesSeveralAsync(Guid filterId, CancellationToken cancellationToken) =>
        await db.ProductFilterValues.Where(t => t.FilterId == filterId).GroupBy(t => t.ProductId).AnyAsync(g => g.Count() > 1, cancellationToken)
        || await db.VariantFilterValues.Where(t => t.FilterId == filterId).GroupBy(t => t.VariantId).AnyAsync(g => g.Count() > 1, cancellationToken);
}
