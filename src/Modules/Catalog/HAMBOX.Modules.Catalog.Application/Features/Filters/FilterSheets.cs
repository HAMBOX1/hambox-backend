using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.SharedKernel.Errors;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Application.Features.Filters;

/// <summary>One thing that stops a sheet from being applied, or that the admin should know about.</summary>
public sealed record FilterImportIssue(int Row, string Message);

/// <summary>
/// One thing an import changes, before and after: the values a product or a variant has for a filter, or (from a library sheet)
/// one setting of a filter or of one of its values.
/// </summary>
public sealed record FilterImportChange(Guid ProductId, string ProductName, string FilterKey, string OldValues, string NewValues)
{
    public Guid? VariantId { get; init; }

    public string? Sku { get; init; }

    /// <summary>The variant took its product's values before the import.</summary>
    public bool OldFollows { get; init; }

    /// <summary>The variant takes its product's values after it.</summary>
    public bool NewFollows { get; init; }

    /// <summary>The value of the filter a library row changes; null when it changes the filter itself.</summary>
    public string? ValueKey { get; init; }

    /// <summary>The column of the library sheet the change comes from.</summary>
    public string? Field { get; init; }
}

public sealed record FilterImportPreviewDto(
    int TotalRows,
    int ProductsToChange,
    int ValuesToAdd,
    int ValuesToRemove,
    IReadOnlyList<FilterImportIssue> Errors,
    IReadOnlyList<FilterImportIssue> Warnings,
    IReadOnlyList<FilterImportChange> Changes,
    IReadOnlyList<string> NewValues,
    bool Applied,
    Guid? LogId)
{
    public int VariantsToChange { get; init; }

    public int FiltersToCreate { get; init; }

    public int FiltersToUpdate { get; init; }

    public int UnchangedRows { get; init; }

    /// <summary>How many changes there are; <see cref="Changes"/> lists the first of them.</summary>
    public int TotalChanges { get; init; }

    /// <summary>Stands for exactly these changes. Sent back when applying, it makes sure that what is applied is what was previewed.</summary>
    public string Fingerprint { get; init; } = string.Empty;
}

public sealed record FilterImportLogDto(
    Guid Id, string Kind, string Mode, string FileName, int RowCount, int ChangedCount,
    string? CreatedBy, DateTimeOffset AppliedOnUtc, DateTimeOffset? UndoneOnUtc);

internal static class FilterSheetErrors
{
    public static readonly Error LogNotFound = new("Filters.ImportNotFound", "This import was not found.");
    public static readonly Error AlreadyUndone = new("Filters.ImportAlreadyUndone", "This import was already undone.");
    public static readonly Error UndoNotSupported = new("Filters.ImportCannotUndo", "A filter library import is undone from Change History.");
    public static readonly Error TooManyRows = new("Filters.TooManyRows", "This is more than one sheet can hold. Export a category at a time.");
}

// -------------------------------------------------------------------------------------------------------------- export

/// <summary>The filter library as a sheet: one row per value (a filter with no values has one row of its own).</summary>
public sealed record ExportFilterDefinitionsQuery : IRequest<Result<FilterSheet>>;

internal sealed class ExportFilterDefinitionsQueryHandler(ICatalogDbContext db) : IRequestHandler<ExportFilterDefinitionsQuery, Result<FilterSheet>>
{
    public static readonly string[] Header =
    [
        "FilterKey", "FilterName", "FilterNameAr", "MultiSelect", "Active", "ShowWhenEmpty", "DefaultExpanded",
        "FilterSort", "OnlyInCategories", "ValueKey", "ValueLabel", "ValueLabelAr", "ValueSort", "ValueActive",
    ];

    public async Task<Result<FilterSheet>> Handle(ExportFilterDefinitionsQuery request, CancellationToken cancellationToken)
    {
        var definitions = await db.FilterDefinitions.AsNoTracking().Include(d => d.Values)
            .OrderBy(d => d.SortOrder).ThenBy(d => d.NameEn).ToListAsync(cancellationToken);

        var slugs = await db.Categories.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Slug, cancellationToken);

        var rows = new List<IReadOnlyList<string>>();
        foreach (var d in definitions)
        {
            string[] head =
            [
                d.Key, d.NameEn, d.NameAr ?? "", Yes(d.IsMultiSelect), Yes(d.IsActive), Yes(d.ShowWhenEmpty), Yes(d.DefaultExpanded),
                d.SortOrder.ToString(), string.Join("|", d.GetScopeCategoryIds().Select(id => slugs.GetValueOrDefault(id)).Where(slug => slug is not null)),
            ];
            if (d.Values.Count == 0)
            {
                rows.Add([.. head, "", "", "", "", ""]);
            }

            foreach (var v in d.Values.OrderBy(v => v.SortOrder))
            {
                rows.Add([.. head, v.Value, v.LabelEn, v.LabelAr ?? "", v.SortOrder.ToString(), Yes(v.IsActive)]);
            }
        }

        return Result.Success(new FilterSheet(Header, rows));
    }

    internal static string Yes(bool value) => value ? "yes" : "no";
}

/// <summary>
/// Products, each followed by its variants, with the custom-filter values they carry (one column per filter, several values joined
/// with "|"). A variant's cell is blank while it takes its product's values. With <see cref="Template"/> the sheet is empty, ready
/// to fill in.
/// </summary>
public sealed record ExportProductFiltersQuery(Guid? CategoryId, IReadOnlyList<Guid>? ProductIds, bool Template) : IRequest<Result<FilterSheet>>;

internal sealed class ExportProductFiltersQueryHandler(ICatalogDbContext db) : IRequestHandler<ExportProductFiltersQuery, Result<FilterSheet>>
{
    internal const int MaxRows = 50_000;

    public async Task<Result<FilterSheet>> Handle(ExportProductFiltersQuery request, CancellationToken cancellationToken)
    {
        var definitions = await db.FilterDefinitions.AsNoTracking().Include(d => d.Values)
            .OrderBy(d => d.SortOrder).ThenBy(d => d.NameEn).ToListAsync(cancellationToken);
        var header = new List<string> { "RecordType", "ProductId", "VariantId", "SKU", "Name", "Category" };
        header.AddRange(definitions.Select(d => d.Key));
        if (request.Template)
        {
            return Result.Success(new FilterSheet(header, []));
        }

        var products = db.Products.AsNoTracking().Where(p => p.PendingMergeIntoProductId == null);
        if (request.ProductIds is { Count: > 0 })
        {
            var ids = request.ProductIds.Distinct().ToList();
            products = products.Where(p => ids.Contains(p.Id));
        }
        else if (request.CategoryId is { } categoryId)
        {
            var scope = await Categories.CategoryFilters.CategoryFilterResolver.DescendantScopeAsync(db, categoryId, cancellationToken);
            products = products.Where(p => scope.Contains(p.CategoryId) || p.AdditionalCategories.Any(pc => scope.Contains(pc.CategoryId)));
        }

        var list = await products.OrderBy(p => p.NameEn).ThenBy(p => p.Id).Take(MaxRows + 1)
            .Select(p => new { p.Id, p.NameEn, p.CategoryId, p.ParentSku })
            .ToListAsync(cancellationToken);
        var productIds = list.Select(p => p.Id).ToList();
        var variants = (await db.ProductVariants.AsNoTracking().Where(v => !v.IsDeleted && productIds.Contains(v.ProductId))
                .Select(v => new { v.Id, v.ProductId, v.Sku, v.NameEn, v.SortOrder }).ToListAsync(cancellationToken))
            .OrderBy(v => v.SortOrder).ThenBy(v => v.Sku, StringComparer.Ordinal).ToLookup(v => v.ProductId);
        if (list.Count + variants.Sum(g => g.Count()) > MaxRows)
        {
            return Result.Failure<FilterSheet>(FilterSheetErrors.TooManyRows);
        }

        var categoryNames = await db.Categories.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.NameEn, cancellationToken);
        var tags = (await db.ProductFilterValues.AsNoTracking().Where(t => productIds.Contains(t.ProductId)).ToListAsync(cancellationToken))
            .ToLookup(t => (t.ProductId, t.FilterId), t => t.FilterValueId);
        var own = (await db.VariantFilters.AsNoTracking().ToListAsync(cancellationToken)).Select(f => (f.VariantId, f.FilterId)).ToHashSet();
        var ownTags = (await db.VariantFilterValues.AsNoTracking().ToListAsync(cancellationToken)).ToLookup(t => (t.VariantId, t.FilterId), t => t.FilterValueId);
        var valueKeys = definitions.SelectMany(d => d.Values).ToDictionary(v => v.Id, v => v.Value);
        string Cell(IEnumerable<Guid> ids) => string.Join("|", ids.Select(id => valueKeys.GetValueOrDefault(id, "")).Where(v => v.Length > 0).OrderBy(v => v, StringComparer.Ordinal));

        var rows = new List<IReadOnlyList<string>>();
        foreach (var product in list)
        {
            var category = categoryNames.GetValueOrDefault(product.CategoryId, "");
            rows.Add(
            [
                "Product", product.Id.ToString(), "", product.ParentSku ?? "", product.NameEn, category,
                .. definitions.Select(d => Cell(tags[(product.Id, d.Id)])),
            ]);
            foreach (var variant in variants[product.Id])
            {
                rows.Add(
                [
                    "Variant", product.Id.ToString(), variant.Id.ToString(), variant.Sku, variant.NameEn ?? product.NameEn, category,
                    .. definitions.Select(d => !own.Contains((variant.Id, d.Id)) ? ""
                        : ownTags[(variant.Id, d.Id)].Any() ? Cell(ownTags[(variant.Id, d.Id)]) : FilterSheetWords.None),
                ]);
            }
        }

        return Result.Success(new FilterSheet(header, rows));
    }
}

// ----------------------------------------------------------------------------------------------------- history / undo

public sealed record GetFilterImportLogsQuery : IRequest<Result<IReadOnlyList<FilterImportLogDto>>>;

internal sealed class GetFilterImportLogsQueryHandler(ICatalogDbContext db) : IRequestHandler<GetFilterImportLogsQuery, Result<IReadOnlyList<FilterImportLogDto>>>
{
    public async Task<Result<IReadOnlyList<FilterImportLogDto>>> Handle(GetFilterImportLogsQuery request, CancellationToken cancellationToken)
    {
        var logs = await db.FilterImportLogs.AsNoTracking().OrderByDescending(l => l.AppliedOnUtc).Take(50).ToListAsync(cancellationToken);
        return Result.Success<IReadOnlyList<FilterImportLogDto>>(logs.Select(l => new FilterImportLogDto(
            l.Id, l.Kind, l.Mode, l.FileName, l.RowCount, l.ChangedCount, l.CreatedBy, l.AppliedOnUtc, l.UndoneOnUtc)).ToList());
    }
}
