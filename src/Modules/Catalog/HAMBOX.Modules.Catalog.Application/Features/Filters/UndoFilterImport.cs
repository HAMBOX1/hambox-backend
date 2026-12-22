using System.Text.Json;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Application.Features.Filters;

/// <summary>What an applied sheet wrote down so that it can be taken back.</summary>
internal static class FilterImportUndo
{
    /// <summary>
    /// A product's change is what was added and removed. A variant's (<paramref name="VariantId"/>) is its own values
    /// <paramref name="Before"/> and <paramref name="After"/>, null while it follows its product.
    /// </summary>
    public sealed record Item(Guid ProductId, Guid FilterId, List<Guid> Added, List<Guid> Removed, Guid? VariantId = null, List<Guid>? Before = null, List<Guid>? After = null);

    public sealed record Payload(List<Item> Changes, List<Guid> CreatedValues);
}

/// <summary>
/// Takes an applied sheet of filter values back. What was edited since the import stays as it is, and so does a value the import
/// created once something else uses it.
/// </summary>
public sealed record UndoFilterImportCommand(Guid LogId) : IRequest<Result>;

internal sealed class UndoFilterImportCommandHandler(ICatalogDbContext db) : IRequestHandler<UndoFilterImportCommand, Result>
{
    public async Task<Result> Handle(UndoFilterImportCommand request, CancellationToken cancellationToken)
    {
        var log = await db.FilterImportLogs.FirstOrDefaultAsync(l => l.Id == request.LogId, cancellationToken);
        if (log is null)
        {
            return Result.Failure(FilterSheetErrors.LogNotFound);
        }

        if (log.UndoneOnUtc is not null)
        {
            return Result.Failure(FilterSheetErrors.AlreadyUndone);
        }

        if (log.Kind != "Products")
        {
            return Result.Failure(FilterSheetErrors.UndoNotSupported);
        }

        var payload = JsonSerializer.Deserialize<FilterImportUndo.Payload>(log.UndoJson, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new([], []);
        var filterIds = payload.Changes.Select(c => c.FilterId).Distinct().ToList();
        var filters = await db.FilterDefinitions.AsNoTracking().Include(d => d.Values).Where(d => filterIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, cancellationToken);
        var values = filters.Values.SelectMany(d => d.Values).Select(v => v.Id).ToHashSet();
        var changes = payload.Changes.Where(c => filters.ContainsKey(c.FilterId)).ToList();

        var freed = new HashSet<(Guid Owner, Guid Value)>();
        foreach (var part in changes.Where(c => c.VariantId is null).Chunk(1000))
        {
            var ids = part.Select(c => c.ProductId).Distinct().ToList();
            var alive = (await db.Products.Where(p => ids.Contains(p.Id)).Select(p => p.Id).ToListAsync(cancellationToken)).ToHashSet();
            var tags = (await db.ProductFilterValues.Where(t => ids.Contains(t.ProductId) && filterIds.Contains(t.FilterId)).ToListAsync(cancellationToken))
                .ToLookup(t => (t.ProductId, t.FilterId));
            foreach (var item in part.Where(c => alive.Contains(c.ProductId)))
            {
                var mine = tags[(item.ProductId, item.FilterId)].ToList();
                if (!filters[item.FilterId].IsMultiSelect && !mine.Select(t => t.FilterValueId).ToHashSet().SetEquals(item.Added))
                {
                    continue; // its one value was changed again since
                }

                var back = mine.Where(t => item.Added.Contains(t.FilterValueId)).ToList();
                db.ProductFilterValues.RemoveRange(back);
                freed.UnionWith(back.Select(t => (t.ProductId, t.FilterValueId)));
                db.ProductFilterValues.AddRange(item.Removed.Where(id => values.Contains(id) && mine.All(t => t.FilterValueId != id))
                    .Select(id => ProductFilterValue.Create(item.ProductId, item.FilterId, id)));
            }
        }

        foreach (var part in changes.Where(c => c.VariantId is not null).Chunk(1000))
        {
            var ids = part.Select(c => c.VariantId!.Value).Distinct().ToList();
            var variants = await db.ProductVariants.Include(v => v.Filters).Include(v => v.FilterValues)
                .Where(v => ids.Contains(v.Id)).ToDictionaryAsync(v => v.Id, cancellationToken);
            foreach (var item in part)
            {
                if (!variants.TryGetValue(item.VariantId!.Value, out var variant))
                {
                    continue;
                }

                var own = variant.Filters.Any(f => f.FilterId == item.FilterId)
                    ? variant.FilterValues.Where(v => v.FilterId == item.FilterId).Select(v => v.FilterValueId).ToHashSet()
                    : null;
                if (own is null ? item.After is null : item.After is not null && own.SetEquals(item.After))
                {
                    variant.SetFilter(item.FilterId, item.Before?.Where(values.Contains));
                    freed.UnionWith((own ?? []).Except(item.Before ?? []).Select(id => (variant.Id, id)));
                }
            }
        }

        if (payload.CreatedValues.Count > 0)
        {
            var used = (await db.ProductFilterValues.AsNoTracking().Where(t => payload.CreatedValues.Contains(t.FilterValueId)).Select(t => new { Owner = t.ProductId, t.FilterValueId }).ToListAsync(cancellationToken))
                .Concat(await db.VariantFilterValues.AsNoTracking().Where(t => payload.CreatedValues.Contains(t.FilterValueId)).Select(t => new { Owner = t.VariantId, t.FilterValueId }).ToListAsync(cancellationToken))
                .Where(t => !freed.Contains((t.Owner, t.FilterValueId))).Select(t => t.FilterValueId).ToHashSet();
            db.FilterValues.RemoveRange((await db.FilterValues.Where(v => payload.CreatedValues.Contains(v.Id)).ToListAsync(cancellationToken)).Where(v => !used.Contains(v.Id)));
        }

        log.MarkUndone();
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}
