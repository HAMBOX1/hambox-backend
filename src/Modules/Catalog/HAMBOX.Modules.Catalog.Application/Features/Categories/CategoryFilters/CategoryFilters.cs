using HAMBOX.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Application.Features.Categories.CategoryFilters;

/// <summary>
/// One filter the admin has put on a category's list. <paramref name="ProductCount"/> is how many products of the category and of
/// those below it use it, themselves or in one of their variants, whatever their status; <paramref name="PublishedCount"/> of them are published.
/// </summary>
public sealed record CategoryFilterItemDto(
    string GroupKey,
    string DefaultName,
    string? DisplayNameEn,
    string? DisplayNameAr,
    bool IsVisible,
    int ProductCount,
    string? DependsOnGroupKey,
    IReadOnlyList<string> DependsOnValues,
    int PublishedCount = 0);

/// <summary>One option value of a filter group (used to pick the values another filter depends on).</summary>
public sealed record FilterGroupValueDto(string Value, string Label);

/// <summary>Every value a filter group has across the catalog.</summary>
public sealed record FilterGroupValuesDto(string GroupKey, IReadOnlyList<FilterGroupValueDto> Values);

/// <summary>An option group that can still be added to the list. Its counts are those of <see cref="CategoryFilterItemDto"/>.</summary>
public sealed record AvailableFilterGroupDto(string GroupKey, string DefaultName, int ProductCount, int PublishedCount = 0);

public sealed record CategoryFilterConfigDto(
    Guid CategoryId,
    bool HasOwnList,
    Guid? InheritedFromCategoryId,
    bool InheritedFromDefault,
    IReadOnlyList<CategoryFilterItemDto> Items,
    IReadOnlyList<AvailableFilterGroupDto> AvailableGroups,
    IReadOnlyList<FilterGroupValuesDto> GroupValues);

/// <summary>Shared lookup used by both the storefront facets and the admin editor.</summary>
internal static class CategoryFilterResolver
{
    /// <summary>The category and every category below it (a platform and its sub-categories); empty for no category.</summary>
    public static async Task<IReadOnlyList<Guid>> DescendantScopeAsync(
        ICatalogDbContext db,
        Guid? categoryId,
        CancellationToken cancellationToken)
    {
        if (categoryId is not { } root)
        {
            return [];
        }

        var parents = await db.Categories.AsNoTracking()
            .Where(c => c.ParentId != null)
            .Select(c => new { c.Id, ParentId = c.ParentId!.Value })
            .ToListAsync(cancellationToken);
        var scope = new List<Guid> { root };
        for (var i = 0; i < scope.Count; i++)
        {
            scope.AddRange(parents.Where(p => p.ParentId == scope[i] && !scope.Contains(p.Id)).Select(p => p.Id));
        }

        return scope;
    }

    /// <summary>The category and all of its ancestors (e.g. Xbox Games and Xbox), nearest first; empty for no category.</summary>
    public static async Task<IReadOnlyList<Guid>> AncestorChainAsync(
        ICatalogDbContext db,
        Guid? categoryId,
        CancellationToken cancellationToken)
    {
        var chain = new List<Guid>();
        var current = categoryId;
        while (current is { } id && !chain.Contains(id))
        {
            chain.Add(id);
            current = await db.Categories.AsNoTracking()
                .Where(c => c.Id == id)
                .Select(c => c.ParentId)
                .FirstOrDefaultAsync(cancellationToken);
        }

        return chain;
    }

    /// <summary>
    /// Finds which category's list applies to <paramref name="categoryId"/>: its own, else the nearest ancestor's,
    /// else the store-wide default; null when nothing has been configured (legacy "show everything").
    /// </summary>
    public static async Task<Guid?> ResolveSourceAsync(
        ICatalogDbContext db,
        Guid? categoryId,
        CancellationToken cancellationToken)
    {
        var configured = (await db.CategoryFacetSettings.AsNoTracking()
                .Select(s => s.CategoryId)
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet();

        if (configured.Count == 0)
        {
            return null;
        }

        var visited = new HashSet<Guid>();
        var current = categoryId;
        while (current is { } id && visited.Add(id))
        {
            if (configured.Contains(id))
            {
                return id;
            }

            current = await db.Categories.AsNoTracking()
                .Where(c => c.Id == id)
                .Select(c => c.ParentId)
                .FirstOrDefaultAsync(cancellationToken);
        }

        return configured.Contains(CategoryFacetSetting.DefaultCategoryId) ? CategoryFacetSetting.DefaultCategoryId : null;
    }
}

public sealed record GetCategoryFilterConfigQuery(Guid CategoryId) : IRequest<Result<CategoryFilterConfigDto>>;

internal sealed class GetCategoryFilterConfigQueryHandler(ICatalogDbContext db)
    : IRequestHandler<GetCategoryFilterConfigQuery, Result<CategoryFilterConfigDto>>
{
    public async Task<Result<CategoryFilterConfigDto>> Handle(
        GetCategoryFilterConfigQuery request,
        CancellationToken cancellationToken)
    {
        var isDefault = request.CategoryId == CategoryFacetSetting.DefaultCategoryId;

        var ownRows = await db.CategoryFacetSettings.AsNoTracking()
            .Where(s => s.CategoryId == request.CategoryId)
            .OrderBy(s => s.SortOrder)
            .ToListAsync(cancellationToken);

        var hasOwnList = ownRows.Count > 0;
        Guid? sourceId = request.CategoryId;
        var inheritedFromDefault = false;
        Guid? inheritedFrom = null;
        var rows = ownRows;

        if (!hasOwnList)
        {
            sourceId = await CategoryFilterResolver.ResolveSourceAsync(
                db, isDefault ? null : request.CategoryId, cancellationToken);

            if (sourceId is { } source)
            {
                rows = await db.CategoryFacetSettings.AsNoTracking()
                    .Where(s => s.CategoryId == source)
                    .OrderBy(s => s.SortOrder)
                    .ToListAsync(cancellationToken);

                inheritedFromDefault = source == CategoryFacetSetting.DefaultCategoryId;
                inheritedFrom = inheritedFromDefault ? null : source;
            }
        }

        // Who uses each filter here (everywhere, for the default list), so the admin sees which ones matter to this category.
        var productScope = db.Products.AsNoTracking().AsQueryable();
        if (!isDefault)
        {
            var scope = await CategoryFilterResolver.DescendantScopeAsync(db, request.CategoryId, cancellationToken);
            productScope = productScope.Where(p =>
                scope.Contains(p.CategoryId) || p.AdditionalCategories.Any(pc => scope.Contains(pc.CategoryId)));
        }

        var answers = db.ProductFilterValues.AsNoTracking().Select(t => new { t.FilterId, t.ProductId })
            .Union(from own in db.VariantFilterValues.AsNoTracking()
                join variant in db.ProductVariants.AsNoTracking() on own.VariantId equals variant.Id
                where !variant.IsDeleted
                select new { own.FilterId, variant.ProductId });
        var uses = db.ProductOptionGroups.AsNoTracking().Select(g => new { g.Key, g.ProductId })
            .Union(answers.Join(db.FilterDefinitions.AsNoTracking(), t => t.FilterId, d => d.Id, (t, d) => new { d.Key, t.ProductId }));
        var usageByKey = await uses
            .Join(productScope, u => u.ProductId, p => p.Id, (u, p) => new { u.Key, Published = p.Status == ProductStatus.Active })
            .GroupBy(u => u.Key)
            .Select(g => new { Key = g.Key, Products = g.Count(), Published = g.Sum(x => x.Published ? 1 : 0) })
            .ToDictionaryAsync(u => u.Key, cancellationToken);

        var allGroups = (await db.ProductOptionGroups.AsNoTracking()
                .GroupBy(g => g.Key)
                .Select(g => new { Key = g.Key, Name = g.Max(x => x.DisplayName)! })
                .ToListAsync(cancellationToken))
            .Concat((await db.FilterDefinitions.AsNoTracking().Where(d => d.IsActive).ToListAsync(cancellationToken))
                .Select(d => new { Key = d.Key, Name = d.NameEn }))
            .DistinctBy(g => g.Key)
            .ToList();
        var nameByKey = allGroups.ToDictionary(g => g.Key, g => g.Name);

        var items = rows
            .Select(r => new CategoryFilterItemDto(
                r.GroupKey,
                nameByKey.GetValueOrDefault(r.GroupKey, r.GroupKey),
                r.DisplayNameEn,
                r.DisplayNameAr,
                r.IsVisible,
                usageByKey.TryGetValue(r.GroupKey, out var u) ? u.Products : 0,
                r.DependsOnGroupKey,
                r.GetDependsOnValues(),
                usageByKey.TryGetValue(r.GroupKey, out var live) ? live.Published : 0))
            .ToList();

        var listed = items.Select(i => i.GroupKey).ToHashSet();
        var available = allGroups
            .Where(g => !listed.Contains(g.Key))
            .Select(g => new AvailableFilterGroupDto(g.Key, g.Name, usageByKey.TryGetValue(g.Key, out var u) ? u.Products : 0, u?.Published ?? 0))
            .OrderByDescending(g => g.ProductCount)
            .ThenBy(g => g.DefaultName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Values per group, so the admin can say "show this filter only when <group> is <value>".
        var valueRows = await db.ProductOptions.AsNoTracking()
            .Join(db.ProductOptionGroups.AsNoTracking(), o => o.OptionGroupId, g => g.Id, (o, g) => new { g.Key, o.Value, o.Label })
            .Distinct()
            .ToListAsync(cancellationToken);
        var groupValues = valueRows
            .GroupBy(r => r.Key)
            .Select(g => new FilterGroupValuesDto(
                g.Key,
                g.GroupBy(r => r.Value)
                    .Select(v => new FilterGroupValueDto(v.Key, v.Max(x => x.Label)!))
                    .OrderBy(v => v.Label, StringComparer.OrdinalIgnoreCase)
                    .ToList()))
            .ToList();

        var customValues = (await db.FilterDefinitions.AsNoTracking().Include(d => d.Values).ToListAsync(cancellationToken))
            .Select(d => new FilterGroupValuesDto(
                d.Key,
                d.Values.OrderBy(v => v.SortOrder).Select(v => new FilterGroupValueDto(v.Value, v.LabelEn)).ToList()));
        groupValues = groupValues.Concat(customValues).ToList();

        return Result.Success(new CategoryFilterConfigDto(
            request.CategoryId, hasOwnList, inheritedFrom, inheritedFromDefault, items, available, groupValues));
    }
}

public sealed record CategoryFilterInput(
    string GroupKey,
    string? DisplayNameEn,
    string? DisplayNameAr,
    bool IsVisible,
    string? DependsOnGroupKey = null,
    IReadOnlyList<string>? DependsOnValues = null);

public sealed record SaveCategoryFilterConfigCommand(Guid CategoryId, IReadOnlyList<CategoryFilterInput> Items)
    : IRequest<Result>;

internal sealed class SaveCategoryFilterConfigCommandHandler(ICatalogDbContext db, ICurrentUserService currentUser)
    : IRequestHandler<SaveCategoryFilterConfigCommand, Result>
{
    public async Task<Result> Handle(SaveCategoryFilterConfigCommand request, CancellationToken cancellationToken)
    {
        var existing = await db.CategoryFacetSettings
            .Where(s => s.CategoryId == request.CategoryId)
            .ToListAsync(cancellationToken);
        FilterListSnapshots.Record(db, request.CategoryId, "Saved", existing, currentUser.UserId);
        db.CategoryFacetSettings.RemoveRange(existing);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var order = 0;
        foreach (var item in request.Items)
        {
            if (string.IsNullOrWhiteSpace(item.GroupKey) || !seen.Add(item.GroupKey.Trim()))
            {
                continue;
            }

            db.CategoryFacetSettings.Add(CategoryFacetSetting.Create(
                request.CategoryId,
                item.GroupKey,
                item.DisplayNameEn,
                item.DisplayNameAr,
                order++,
                item.IsVisible,
                // A filter cannot depend on itself.
                string.Equals(item.DependsOnGroupKey, item.GroupKey, StringComparison.OrdinalIgnoreCase) ? null : item.DependsOnGroupKey,
                item.DependsOnValues));
        }

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

/// <summary>Removes a category's own list so it goes back to inheriting.</summary>
public sealed record ResetCategoryFilterConfigCommand(Guid CategoryId) : IRequest<Result>;

internal sealed class ResetCategoryFilterConfigCommandHandler(ICatalogDbContext db, ICurrentUserService currentUser)
    : IRequestHandler<ResetCategoryFilterConfigCommand, Result>
{
    public async Task<Result> Handle(ResetCategoryFilterConfigCommand request, CancellationToken cancellationToken)
    {
        var existing = await db.CategoryFacetSettings
            .Where(s => s.CategoryId == request.CategoryId)
            .ToListAsync(cancellationToken);
        FilterListSnapshots.Record(db, request.CategoryId, "Reset", existing, currentUser.UserId);
        db.CategoryFacetSettings.RemoveRange(existing);
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

/// <summary>One earlier version of a category's filter list.</summary>
public sealed record FilterListHistoryDto(Guid Id, string Action, int ItemCount, string? ChangedBy, DateTimeOffset ChangedOnUtc);

public static class FilterListSnapshots
{
    /// <summary>Remembers the list as it is now (before the change about to be saved). An empty list is not worth a version.</summary>
    public static void Record(ICatalogDbContext db, Guid categoryId, string action, IReadOnlyCollection<CategoryFacetSetting> current, string? userId)
    {
        if (current.Count == 0)
        {
            return;
        }

        var snapshot = current.OrderBy(s => s.SortOrder)
            .Select(s => new CategoryFilterInput(s.GroupKey, s.DisplayNameEn, s.DisplayNameAr, s.IsVisible, s.DependsOnGroupKey, s.GetDependsOnValues()))
            .ToList();
        db.FilterListHistories.Add(FilterListHistory.Create(
            categoryId, action, System.Text.Json.JsonSerializer.Serialize(snapshot), snapshot.Count, userId));
    }
}

public sealed record GetFilterListHistoryQuery(Guid CategoryId) : IRequest<Result<IReadOnlyList<FilterListHistoryDto>>>;

internal sealed class GetFilterListHistoryQueryHandler(ICatalogDbContext db)
    : IRequestHandler<GetFilterListHistoryQuery, Result<IReadOnlyList<FilterListHistoryDto>>>
{
    public async Task<Result<IReadOnlyList<FilterListHistoryDto>>> Handle(GetFilterListHistoryQuery request, CancellationToken cancellationToken)
    {
        var rows = await db.FilterListHistories.AsNoTracking()
            .Where(h => h.CategoryId == request.CategoryId)
            .OrderByDescending(h => h.ChangedOnUtc)
            .Take(30)
            .ToListAsync(cancellationToken);
        return Result.Success<IReadOnlyList<FilterListHistoryDto>>(
            rows.Select(h => new FilterListHistoryDto(h.Id, h.Action, h.ItemCount, h.ChangedBy, h.ChangedOnUtc)).ToList());
    }
}

/// <summary>Brings an earlier version of the list back (the current one is kept as a version too, so this can be undone).</summary>
public sealed record RestoreFilterListCommand(Guid CategoryId, Guid HistoryId) : IRequest<Result>;

internal sealed class RestoreFilterListCommandHandler(ICatalogDbContext db, ICurrentUserService currentUser)
    : IRequestHandler<RestoreFilterListCommand, Result>
{
    private static readonly SharedKernel.Errors.Error NotFound = new("Filters.VersionNotFound", "This version was not found.");

    public async Task<Result> Handle(RestoreFilterListCommand request, CancellationToken cancellationToken)
    {
        var version = await db.FilterListHistories.AsNoTracking()
            .FirstOrDefaultAsync(h => h.Id == request.HistoryId && h.CategoryId == request.CategoryId, cancellationToken);
        if (version is null)
        {
            return Result.Failure(NotFound);
        }

        var items = System.Text.Json.JsonSerializer.Deserialize<List<CategoryFilterInput>>(
            version.SnapshotJson, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)) ?? [];

        var existing = await db.CategoryFacetSettings.Where(s => s.CategoryId == request.CategoryId).ToListAsync(cancellationToken);
        FilterListSnapshots.Record(db, request.CategoryId, "Restored", existing, currentUser.UserId);
        db.CategoryFacetSettings.RemoveRange(existing);

        var order = 0;
        foreach (var item in items)
        {
            db.CategoryFacetSettings.Add(CategoryFacetSetting.Create(
                request.CategoryId, item.GroupKey, item.DisplayNameEn, item.DisplayNameAr, order++, item.IsVisible,
                item.DependsOnGroupKey, item.DependsOnValues));
        }

        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}
