using System.Text.Json;
using HAMBOX.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Catalog.Application.Features.Filters;

/// <summary>
/// Checks (and with <see cref="Apply"/> applies) a sheet of filter values. Only the filter values of the listed products and
/// variants change: never prices, stock, suppliers, orders or the products themselves. Columns that are not in the sheet are left
/// alone; unknown products or values stop the import unless new values are explicitly allowed.
/// <para>
/// RecordType says whose values a row holds. "Variant" rows change that variant alone: a blank cell leaves it as it is in every
/// mode, "(none)" gives it an empty answer of its own, "(inherit)" makes it take its product's values again. A row without a
/// RecordType changes the product, whichever of its SKUs it names, as sheets always did.
/// </para>
/// </summary>
public sealed record ImportProductFiltersCommand(
    FilterSheet Sheet,
    string FileName,
    string FileHash,
    FilterAssignMode Mode,
    bool AllowNewValues,
    bool Apply,
    string? Fingerprint = null) : IRequest<Result<FilterImportPreviewDto>>;

internal sealed class ImportProductFiltersCommandHandler(ICatalogDbContext db, ICurrentUserService currentUser)
    : IRequestHandler<ImportProductFiltersCommand, Result<FilterImportPreviewDto>>
{
    private const int MaxChangesShown = 300;
    private const int ChunkSize = 1000;
    private static readonly HashSet<string> IgnoredColumns =
        ["recordtype", "productid", "variantid", "sku", "name", "productname", "category", "platform", "image"];

    private sealed record KnownProduct(Guid Id, string Name, string? Sku);

    private sealed record KnownVariant(Guid Id, Guid ProductId, string Sku);

    /// <summary>What the rows of one product or variant ask of one filter. Null keys: follow the product again.</summary>
    private sealed record Wish(int FirstRow, List<string> Keys, bool Clears, bool Inherits)
    {
        public List<int> Rows { get; } = [FirstRow];
    }

    /// <summary>Null keys: the variant follows its product.</summary>
    private sealed record PlannedChange(
        KnownProduct Product, KnownVariant? Variant, FilterDefinition Filter, List<string>? Old, List<string>? New, List<string> OldShown, List<string> NewShown, List<int> Rows);

    public async Task<Result<FilterImportPreviewDto>> Handle(ImportProductFiltersCommand request, CancellationToken cancellationToken)
    {
        var errors = new List<FilterImportIssue>();
        var warnings = new List<FilterImportIssue>();
        var sheet = request.Sheet;
        FilterImportPreviewDto Stopped() => new(sheet.Rows.Count, 0, 0, 0, errors, warnings, [], [], false, null);

        var headings = sheet.Header.Select(SheetText.Norm).ToList();
        int typeColumn = headings.IndexOf("recordtype"), idColumn = headings.IndexOf("productid"), variantColumn = headings.IndexOf("variantid"), skuColumn = headings.IndexOf("sku");
        if (idColumn < 0 && skuColumn < 0 && variantColumn < 0)
        {
            errors.Add(new FilterImportIssue(1, Say("The sheet needs a ProductId or a SKU column to find the products.", "يحتاج الشيت عمود ProductId أو SKU لمعرفة المنتجات.")));
            return Result.Success(Stopped());
        }

        var definitions = await db.FilterDefinitions.Include(d => d.Values).ToListAsync(cancellationToken);
        var columns = Columns(sheet, headings, [typeColumn, idColumn, variantColumn, skuColumn], definitions, errors, warnings);
        if (columns.Count == 0)
        {
            if (errors.Count == 0)
            {
                errors.Add(new FilterImportIssue(1, Say("No column of the sheet matches one of your filters.", "لا يوجد في الشيت عمود يطابق أحد فلاترك.")));
            }

            return Result.Success(Stopped());
        }

        // ---------- whose values each row holds ----------
        string Cell(int row, int column) => column >= 0 && column < sheet.Rows[row].Count ? sheet.Rows[row][column].Trim() : string.Empty;
        var (products, variants) = await LoadAsync(
            Enumerable.Range(0, sheet.Rows.Count).SelectMany(r => new[] { Cell(r, idColumn) }).ToList(),
            Enumerable.Range(0, sheet.Rows.Count).Select(r => Cell(r, variantColumn)).ToList(),
            Enumerable.Range(0, sheet.Rows.Count).Select(r => Cell(r, skuColumn)).ToList(), cancellationToken);
        var productBySku = products.Values.Where(p => p.Sku is not null).ToLookup(p => p.Sku!.ToUpperInvariant());
        var variantBySku = variants.Values.ToDictionary(v => v.Sku.ToUpperInvariant());

        var wishes = new Dictionary<(Guid Product, Guid? Variant, Guid Filter), Wish>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newValues = new Dictionary<(Guid Filter, string Key), string>();
        var badRows = new HashSet<int>();
        for (var r = 0; r < sheet.Rows.Count; r++)
        {
            var number = sheet.NumberOf(r);
            void Refuse(string message)
            {
                errors.Add(new FilterImportIssue(number, message));
                badRows.Add(number);
            }

            var (product, variant, twin) = Find(Cell(r, typeColumn), Cell(r, idColumn), Cell(r, variantColumn), Cell(r, skuColumn), Refuse);
            if (product is null)
            {
                continue;
            }

            if (!seen.Add(twin))
            {
                Refuse(Say($"“{variant?.Sku ?? product.Name}” appears more than once in the sheet.", $"«{variant?.Sku ?? product.Name}» مكرر في الشيت."));
                continue;
            }

            foreach (var (column, filter) in columns)
            {
                var cell = Cell(r, column);
                var none = FilterSheetWords.IsNone(cell);
                var inherit = FilterSheetWords.IsInherit(cell);
                if (cell.Length == 0 && (variant is not null || request.Mode != FilterAssignMode.Replace))
                {
                    continue;
                }

                if (inherit && variant is null)
                {
                    Refuse(Say($"{FilterSheetWords.Inherit} is only for a variant: a product has nothing to take “{filter.NameEn}” from.", $"كلمة {FilterSheetWords.Inherit} للخيارات فقط: المنتج ليس له ما يأخذ منه «{filter.NameEn}»."));
                    continue;
                }

                if ((none || inherit) && request.Mode == FilterAssignMode.Remove)
                {
                    Refuse(Say($"“{filter.NameEn}”: list the values to remove. {(none ? FilterSheetWords.None : FilterSheetWords.Inherit)} can't be used when removing.", $"«{filter.NameEn}»: اكتب القيم المطلوب إزالتها. لا يمكن استخدام {(none ? FilterSheetWords.None : FilterSheetWords.Inherit)} عند الإزالة."));
                    continue;
                }

                var keys = none || inherit ? [] : Keys(filter, cell, request.AllowNewValues, newValues, Refuse);
                if (!filter.IsMultiSelect && keys.Count > 1)
                {
                    Refuse(Say($"“{filter.NameEn}” allows one value, but the cell has {keys.Count}.", $"الفلتر «{filter.NameEn}» يقبل قيمة واحدة، والخلية بها {keys.Count}."));
                    continue;
                }

                var slot = (product.Id, variant?.Id, filter.Id);
                if (wishes.TryGetValue(slot, out var wish))
                {
                    wish.Keys.AddRange(keys);
                    wish.Rows.Add(number);
                    wishes[slot] = wish with { Clears = wish.Clears || none };
                }
                else
                {
                    wishes[slot] = new Wish(number, keys, none, inherit);
                }
            }
        }

        // ---------- what that changes: the products first, because a variant that follows one starts from what it will have ----------
        var filterIds = columns.Select(c => c.Filter.Id).ToList();
        var filterById = columns.ToDictionary(c => c.Filter.Id, c => c.Filter);
        var keyById = columns.SelectMany(c => c.Filter.Values).ToDictionary(v => v.Id, v => v.Value);
        var current = await CurrentAsync(products.Keys.ToList(), variants.Keys.ToList(), filterIds, keyById, cancellationToken);
        var planned = new List<PlannedChange>();
        foreach (var ((productId, variantId, filterId), wish) in wishes.OrderBy(w => w.Key.Variant is not null))
        {
            var filter = filterById[filterId];
            var product = products[productId];
            var variant = variantId is { } id ? variants[id] : null;
            var asked = wish.Keys.Distinct().ToList();
            if (!filter.IsMultiSelect && asked.Count > 1)
            {
                errors.Add(new FilterImportIssue(wish.FirstRow, Say($"“{filter.NameEn}” allows one value, but the rows of “{product.Name}” give {asked.Count}.", $"الفلتر «{filter.NameEn}» يقبل قيمة واحدة، وصفوف «{product.Name}» بها {asked.Count}.")));
                continue;
            }

            if (wish.Clears && asked.Count > 0)
            {
                errors.Add(new FilterImportIssue(wish.FirstRow, Say($"“{filter.NameEn}”: one row of “{product.Name}” says {FilterSheetWords.None} and another gives values.", $"«{filter.NameEn}»: أحد صفوف «{product.Name}» به {FilterSheetWords.None} وصف آخر به قيم.")));
                continue;
            }

            var followed = current.Product.GetValueOrDefault((productId, filterId)) ?? [];
            var own = variant is null ? followed : current.Variant.GetValueOrDefault((variant.Id, filterId));
            var start = own ?? followed;
            List<string>? result = wish.Inherits ? null
                : wish.Clears ? []
                : request.Mode switch
                {
                    FilterAssignMode.Replace => asked,
                    FilterAssignMode.Remove => start.Except(asked).ToList(),
                    _ => asked.Count > 0 && !filter.IsMultiSelect ? asked : start.Union(asked).ToList(), // one value is swapped, not stacked
                };

            // Adding what a following variant has anyway, or removing what it does not have, is no reason to stop following.
            var untouched = own is null && !wish.Clears && request.Mode != FilterAssignMode.Replace && result is not null && result.ToHashSet().SetEquals(start);
            if (untouched || (own is null ? result is null : result is not null && result.ToHashSet().SetEquals(own)))
            {
                continue;
            }

            if (variant is null)
            {
                current.Product[(productId, filterId)] = result!;
            }

            planned.Add(new PlannedChange(product, variant, filter, own, result, start, result ?? followed, wish.Rows));
        }

        var described = planned.Select(p => Describe(p, newValues)).ToList();
        var fingerprint = SheetText.Fingerprint(described
            .Select(c => $"{c.ProductId}|{c.VariantId}|{c.FilterKey}|{c.OldFollows}|{c.OldValues}|{c.NewFollows}|{c.NewValues}").Order(StringComparer.Ordinal));
        if (request.Apply && request.Fingerprint is { Length: > 0 } previewed && previewed != fingerprint && errors.Count == 0)
        {
            errors.Add(new FilterImportIssue(0, Say("Something this sheet touches was changed after the preview. Preview it again before applying.", "تغيّر شيء مما يعدّله هذا الشيت بعد المعاينة. افحصه مرة أخرى قبل التطبيق.")));
        }

        // A file already in place has nothing left to do. Once something moved since (or the import was undone in Change History) it may run again.
        if (request.Apply && planned.Count == 0 && errors.Count == 0 && await db.FilterImportLogs.AsNoTracking().AnyAsync(
            l => l.Kind == "Products" && l.FileHash == request.FileHash && l.Mode == request.Mode.ToString() && l.UndoneOnUtc == null, cancellationToken))
        {
            errors.Add(new FilterImportIssue(0, Say("This exact file was already applied in this mode, and everything in it is in place.", "تم تطبيق هذا الملف نفسه بهذه الطريقة من قبل، وكل ما فيه موجود.")));
        }

        var log = request.Apply && errors.Count == 0 && planned.Count > 0 ? await ApplyAsync(request, planned, newValues, cancellationToken) : null;
        var changedRows = planned.SelectMany(p => p.Rows).ToHashSet();
        return Result.Success(new FilterImportPreviewDto(
            sheet.Rows.Count,
            planned.Where(p => p.Variant is null).Select(p => p.Product.Id).Distinct().Count(),
            planned.Sum(p => p.NewShown.Except(p.OldShown).Count()),
            planned.Sum(p => p.OldShown.Except(p.NewShown).Count()),
            errors, warnings, described.Take(MaxChangesShown).ToList(),
            newValues.Select(n => $"{filterById[n.Key.Filter].NameEn}: {n.Value}").ToList(),
            log is not null, log?.Id)
        {
            VariantsToChange = planned.Where(p => p.Variant is not null).Select(p => p.Variant!.Id).Distinct().Count(),
            UnchangedRows = Enumerable.Range(0, sheet.Rows.Count).Select(sheet.NumberOf).Count(n => !changedRows.Contains(n) && !badRows.Contains(n)),
            TotalChanges = planned.Count,
            Fingerprint = fingerprint,
        });

        (KnownProduct? Product, KnownVariant? Variant, string Twin) Find(string type, string idText, string variantText, string sku, Action<string> refuse)
        {
            var upper = sku.ToUpperInvariant();
            KnownProduct? byId = Guid.TryParse(idText, out var parsed) ? products.GetValueOrDefault(parsed) : null;
            (KnownProduct?, KnownVariant?, string) No(string message)
            {
                refuse(message);
                return (null, null, string.Empty);
            }

            switch (type.ToLowerInvariant())
            {
                case "" when variantText.Length > 0:
                    return No(Say("RecordType is blank although the row names a VariantId. Write Variant or Product.", "عمود RecordType فارغ مع أن الصف به VariantId. اكتب Variant أو Product."));
                case "":
                    var target = byId
                        ?? (variantBySku.TryGetValue(upper, out var one) ? products.GetValueOrDefault(one.ProductId) : null)
                        ?? (productBySku[upper].Take(2).ToList() is [var only] ? only : null);
                    return target is null
                        ? No(Say($"No product found for {(idText.Length == 0 ? "SKU " + sku : "ProductId " + idText)}.", $"لا يوجد منتج له {(idText.Length == 0 ? "SKU " + sku : "ProductId " + idText)}."))
                        : (target, null, sku.Length == 0 ? idText : sku);
                case "product" or "parent":
                    if (idText.Length > 0 && byId is null)
                    {
                        return No(Say($"No product found for ProductId {idText}.", $"لا يوجد منتج له ProductId {idText}."));
                    }

                    if (variantText.Length > 0 || (byId is null && variantBySku.ContainsKey(upper)))
                    {
                        return No(Say("This row names a variant. Set RecordType to Variant to change that variant, or give the ProductId alone.", "هذا الصف يخص خيارًا. اكتب Variant في RecordType لتغيير الخيار، أو اكتب ProductId وحده."));
                    }

                    var parent = byId ?? (productBySku[upper].Take(2).ToList() is [var sole] ? sole : null);
                    return parent is null ? No(sku.Length == 0 ? Say("The row needs a ProductId or a SKU.", "يحتاج الصف ProductId أو SKU.") : Say($"No product found for SKU {sku}.", $"لا يوجد منتج له SKU {sku}."))
                        : byId is not null && sku.Length > 0 && !upper.Equals(byId.Sku?.ToUpperInvariant(), StringComparison.Ordinal) ? No(Say($"SKU {sku} is not the SKU of “{byId.Name}”.", $"الكود {sku} ليس كود «{byId.Name}»."))
                        : (parent, null, $"product {parent.Id}");
                case "variant":
                    var bySku = variantBySku.GetValueOrDefault(upper);
                    var byKey = Guid.TryParse(variantText, out var variantId) ? variants.GetValueOrDefault(variantId) : null;
                    if ((variantText.Length > 0 && byKey is null) || (sku.Length > 0 && bySku is null))
                    {
                        return No(Say($"No variant found for {(variantText.Length > 0 && byKey is null ? "VariantId " + variantText : "SKU " + sku)}.", $"لا يوجد خيار له {(variantText.Length > 0 && byKey is null ? "VariantId " + variantText : "SKU " + sku)}."));
                    }

                    if ((byKey ?? bySku) is not { } found)
                    {
                        return No(Say("A variant's row needs its SKU or its VariantId.", "يحتاج صف الخيار SKU أو VariantId."));
                    }

                    return byKey is not null && bySku is not null && byKey != bySku ? No(Say($"VariantId and SKU {sku} are two different variants.", $"المكتوب في VariantId والكود {sku} خياران مختلفان."))
                        : idText.Length > 0 && byId?.Id != found.ProductId ? No(Say($"SKU {found.Sku} belongs to another product than ProductId {idText}.", $"الكود {found.Sku} تابع لمنتج غير ProductId {idText}."))
                        : products.TryGetValue(found.ProductId, out var owner) ? (owner, found, $"variant {found.Id}")
                        : No(Say($"The product of SKU {found.Sku} was deleted.", $"منتج الكود {found.Sku} محذوف."));
                default:
                    return No(Say($"RecordType “{type}” is not known. Write Product or Variant.", $"قيمة RecordType «{type}» غير معروفة. اكتب Product أو Variant."));
            }
        }
    }

    private static List<(int Column, FilterDefinition Filter)> Columns(
        FilterSheet sheet, List<string> headings, int[] identity, List<FilterDefinition> definitions, List<FilterImportIssue> errors, List<FilterImportIssue> warnings)
    {
        var columns = new List<(int Column, FilterDefinition Filter)>();
        for (var c = 0; c < sheet.Header.Count; c++)
        {
            var heading = sheet.Header[c].Trim();
            if (heading.Length == 0 || identity.Contains(c) || (IgnoredColumns.Contains(headings[c]) && definitions.All(d => d.Key != heading)))
            {
                continue;
            }

            switch (SheetText.Filters(definitions, heading))
            {
                case []:
                    warnings.Add(new FilterImportIssue(1, Say($"Column “{heading}” is not one of your filters, so it was ignored.", $"العمود «{heading}» ليس من فلاترك، لذلك تم تجاهله.")));
                    break;
                case [var filter] when columns.Any(x => x.Filter == filter):
                    errors.Add(new FilterImportIssue(1, Say($"Column “{heading}” repeats the filter “{filter.NameEn}”.", $"العمود «{heading}» يكرر الفلتر «{filter.NameEn}».")));
                    break;
                case [var filter]:
                    columns.Add((c, filter));
                    break;
                case var several:
                    errors.Add(new FilterImportIssue(1, Say($"Column “{heading}” could be any of {several.Count} filters. Write the key of the one you mean: {string.Join(", ", several.Select(d => d.Key))}.", $"العمود «{heading}» ينطبق على {several.Count} فلاتر. اكتب مفتاح المقصود: {string.Join(", ", several.Select(d => d.Key))}.")));
                    break;
            }
        }

        return columns;
    }

    private static List<string> Keys(
        FilterDefinition filter, string cell, bool allowNew, Dictionary<(Guid Filter, string Key), string> newValues, Action<string> refuse)
    {
        var keys = new List<string>();
        foreach (var text in SheetText.Split(filter, cell))
        {
            var found = SheetText.Values(filter, text);
            var slug = FilterDefinition.NormalizeKey(text);
            if (found.Count == 1)
            {
                keys.Add(found[0].Value);
            }
            else if (found.Count > 1)
            {
                refuse(Say($"“{text}” could be any of {found.Count} values of “{filter.NameEn}”. Write the key of the one you mean: {string.Join(", ", found.Select(v => v.Value))}.", $"«{text}» تنطبق على {found.Count} قيم في «{filter.NameEn}». اكتب مفتاح المقصودة: {string.Join(", ", found.Select(v => v.Value))}."));
            }
            else if (!allowNew)
            {
                refuse(Say($"“{text}” is not a value of “{filter.NameEn}”. Add it to the filter first (or allow new values).", $"«{text}» ليست قيمة في «{filter.NameEn}». أضفها إلى الفلتر أولًا (أو اسمح بإنشاء القيم الجديدة)."));
            }
            else if (slug.Length == 0 || text.Length > 200)
            {
                refuse(Say($"“{text}” is not a usable value.", $"«{text}» لا تصلح كقيمة."));
            }
            else if (filter.Values.FirstOrDefault(v => v.Value == slug)?.LabelEn is { } taken
                || (newValues.TryGetValue((filter.Id, slug), out taken) && SheetText.Loose(taken) != SheetText.Loose(text)))
            {
                refuse(Say($"“{text}” would get the key “{slug}”, which “{taken}” has. Add it to “{filter.NameEn}” by hand with a key of its own.", $"سيكون مفتاح «{text}» هو «{slug}»، وهو مستخدم للقيمة «{taken}». أضفها يدويًا إلى «{filter.NameEn}» بمفتاح خاص بها."));
            }
            else
            {
                newValues.TryAdd((filter.Id, slug), text);
                keys.Add(slug);
            }
        }

        return keys.Distinct().ToList();
    }

    private static FilterImportChange Describe(PlannedChange change, Dictionary<(Guid Filter, string Key), string> newValues)
    {
        string Labels(IEnumerable<string> keys) => string.Join(" | ", keys.Select(k =>
            change.Filter.Values.FirstOrDefault(v => v.Value == k)?.LabelEn ?? newValues.GetValueOrDefault((change.Filter.Id, k), k)));
        return new FilterImportChange(change.Product.Id, change.Product.Name, change.Filter.Key, Labels(change.OldShown), Labels(change.NewShown))
        {
            VariantId = change.Variant?.Id,
            Sku = change.Variant?.Sku,
            OldFollows = change.Old is null,
            NewFollows = change.New is null,
        };
    }

    // ---------- reading the catalog ----------

    private async Task<(Dictionary<Guid, KnownProduct> Products, Dictionary<Guid, KnownVariant> Variants)> LoadAsync(
        List<string> productIds, List<string> variantIds, List<string> skus, CancellationToken cancellationToken)
    {
        static List<Guid> Ids(IEnumerable<string> texts) => texts.Select(t => Guid.TryParse(t, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().ToList();
        var written = skus.Where(s => s.Length > 0).SelectMany(s => new[] { s, s.ToUpperInvariant() }).Distinct().ToList();
        var variants = new Dictionary<Guid, KnownVariant>();
        var live = db.ProductVariants.AsNoTracking().Where(v => !v.IsDeleted);
        await EachAsync(Ids(variantIds), async part => Keep(await live.Where(v => part.Contains(v.Id)).Select(v => new KnownVariant(v.Id, v.ProductId, v.Sku)).ToListAsync(cancellationToken)));
        await EachAsync(written, async part => Keep(await live.Where(v => part.Contains(v.Sku)).Select(v => new KnownVariant(v.Id, v.ProductId, v.Sku)).ToListAsync(cancellationToken)));

        var products = new Dictionary<Guid, KnownProduct>();
        await EachAsync(Ids(productIds).Union(variants.Values.Select(v => v.ProductId)).ToList(), async part =>
            KeepProducts(await db.Products.AsNoTracking().Where(p => part.Contains(p.Id)).Select(p => new KnownProduct(p.Id, p.NameEn, p.ParentSku)).ToListAsync(cancellationToken)));
        await EachAsync(written, async part =>
            KeepProducts(await db.Products.AsNoTracking().Where(p => p.ParentSku != null && part.Contains(p.ParentSku)).Select(p => new KnownProduct(p.Id, p.NameEn, p.ParentSku)).ToListAsync(cancellationToken)));
        return (products, variants);

        void Keep(List<KnownVariant> found) => found.ForEach(v => variants[v.Id] = v);
        void KeepProducts(List<KnownProduct> found) => found.ForEach(p => products[p.Id] = p);
    }

    private async Task<(Dictionary<(Guid, Guid), List<string>> Product, Dictionary<(Guid, Guid), List<string>> Variant)> CurrentAsync(
        List<Guid> productIds, List<Guid> variantIds, List<Guid> filterIds, Dictionary<Guid, string> keyById, CancellationToken cancellationToken)
    {
        var ofProducts = new Dictionary<(Guid, Guid), List<string>>();
        var ofVariants = new Dictionary<(Guid, Guid), List<string>>();
        await EachAsync(productIds, async part =>
        {
            foreach (var tag in await db.ProductFilterValues.AsNoTracking().Where(t => filterIds.Contains(t.FilterId) && part.Contains(t.ProductId)).ToListAsync(cancellationToken))
            {
                Add(ofProducts, (tag.ProductId, tag.FilterId), tag.FilterValueId);
            }
        });
        await EachAsync(variantIds, async part =>
        {
            foreach (var own in await db.VariantFilters.AsNoTracking().Where(f => filterIds.Contains(f.FilterId) && part.Contains(f.VariantId)).ToListAsync(cancellationToken))
            {
                ofVariants[(own.VariantId, own.FilterId)] = [];
            }

            foreach (var tag in await db.VariantFilterValues.AsNoTracking().Where(t => filterIds.Contains(t.FilterId) && part.Contains(t.VariantId)).ToListAsync(cancellationToken))
            {
                Add(ofVariants, (tag.VariantId, tag.FilterId), tag.FilterValueId);
            }
        });
        return (ofProducts, ofVariants);

        void Add(Dictionary<(Guid, Guid), List<string>> into, (Guid, Guid) slot, Guid valueId)
        {
            if (!keyById.TryGetValue(valueId, out var key))
            {
                return;
            }

            if (!into.TryGetValue(slot, out var keys))
            {
                into[slot] = keys = [];
            }

            keys.Add(key);
        }
    }

    private static async Task EachAsync<T>(List<T> all, Func<List<T>, Task> read)
    {
        foreach (var part in all.Chunk(ChunkSize))
        {
            await read(part.ToList());
        }
    }

    // ---------- applying ----------

    private async Task<FilterImportLog> ApplyAsync(
        ImportProductFiltersCommand request, List<PlannedChange> planned, Dictionary<(Guid Filter, string Key), string> newValues, CancellationToken cancellationToken)
    {
        var created = new List<Guid>();
        foreach (var filter in planned.Select(p => p.Filter).Distinct())
        {
            foreach (var key in planned.Where(p => p.Filter == filter).SelectMany(p => p.New ?? []).Distinct().Where(k => filter.Values.All(v => v.Value != k)).ToList())
            {
                var value = filter.AddValue(key, newValues[(filter.Id, key)], null, filter.Values.Count == 0 ? 0 : filter.Values.Max(v => v.SortOrder) + 1);
                db.FilterValues.Add(value);
                created.Add(value.Id);
            }
        }

        List<Guid>? Ids(FilterDefinition filter, List<string>? keys) => keys?.Select(k => filter.Values.First(v => v.Value == k).Id).ToList();
        var undo = new List<FilterImportUndo.Item>();
        await EachAsync(planned.Where(p => p.Variant is null).ToList(), async part =>
        {
            var ids = part.Select(p => p.Product.Id).Distinct().ToList();
            var filters = part.Select(p => p.Filter.Id).Distinct().ToList();
            var tags = (await db.ProductFilterValues.Where(t => ids.Contains(t.ProductId) && filters.Contains(t.FilterId)).ToListAsync(cancellationToken))
                .ToLookup(t => (t.ProductId, t.FilterId));
            foreach (var change in part)
            {
                var wanted = Ids(change.Filter, change.New)!;
                var mine = tags[(change.Product.Id, change.Filter.Id)].ToList();
                var added = wanted.Except(mine.Select(t => t.FilterValueId)).ToList();
                var removed = mine.Where(t => !wanted.Contains(t.FilterValueId)).ToList();
                db.ProductFilterValues.RemoveRange(removed);
                db.ProductFilterValues.AddRange(added.Select(id => ProductFilterValue.Create(change.Product.Id, change.Filter.Id, id)));
                undo.Add(new(change.Product.Id, change.Filter.Id, added, removed.Select(t => t.FilterValueId).ToList()));
            }
        });
        await EachAsync(planned.Where(p => p.Variant is not null).ToList(), async part =>
        {
            var ids = part.Select(p => p.Variant!.Id).Distinct().ToList();
            var tracked = await db.ProductVariants.Include(v => v.Filters).Include(v => v.FilterValues)
                .Where(v => ids.Contains(v.Id)).ToDictionaryAsync(v => v.Id, cancellationToken);
            foreach (var change in part)
            {
                var after = Ids(change.Filter, change.New);
                tracked[change.Variant!.Id].SetFilter(change.Filter.Id, after);
                undo.Add(new(change.Product.Id, change.Filter.Id, [], [], change.Variant.Id, Ids(change.Filter, change.Old), after));
            }
        });

        var log = FilterImportLog.Create(
            "Products", request.Mode.ToString(), request.FileName, request.FileHash, request.Sheet.Rows.Count,
            planned.Select(p => p.Variant?.Id ?? p.Product.Id).Distinct().Count(),
            JsonSerializer.Serialize(new FilterImportUndo.Payload(undo, created)), currentUser.UserId);
        db.FilterImportLogs.Add(log);
        await db.SaveChangesAsync(cancellationToken);
        return log;
    }
}
