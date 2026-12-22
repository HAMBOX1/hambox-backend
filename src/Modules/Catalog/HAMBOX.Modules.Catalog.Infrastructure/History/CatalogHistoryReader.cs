using System.Text.Json.Nodes;
using HAMBOX.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.History;
using HAMBOX.Modules.Catalog.Domain.History;
using HAMBOX.Modules.Catalog.Infrastructure.Persistence;
using HAMBOX.SharedKernel.Results;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Infrastructure.History;

internal sealed class CatalogHistoryReader(CatalogDbContext db, IUserDirectory users, ICurrentUserPermissions permissions) : ICatalogHistoryReader
{
    /// <summary>Products and categories are kept when deleted, so the database calls it an update. To a person it is a deletion.</summary>
    private const string SoftDeleted = "\"IsDeleted\":true";

    public async Task<PagedResult<CatalogOperationDto>> ListAsync(CatalogHistoryFilter filter, Guid? operationId, CancellationToken cancellationToken)
    {
        var page = Math.Max(1, filter.Page);
        var pageSize = Math.Clamp(filter.PageSize <= 0 ? 20 : filter.PageSize, 1, 100);
        var query = db.CatalogOperations.AsNoTracking();
        if (operationId is { } one)
        {
            query = query.Where(o => o.Id == one);
        }

        if (filter.Source is { } source)
        {
            query = query.Where(o => o.Source == source);
        }

        if (filter.PackageJobId is { } job)
        {
            query = query.Where(o => o.PackageJobId == job);
        }

        if (filter.From is { } from)
        {
            query = query.Where(o => o.OccurredOnUtc >= from);
        }

        if (filter.To is { } to)
        {
            query = query.Where(o => o.OccurredOnUtc < to);
        }

        if (filter.RootId is { } root)
        {
            query = query.Where(o => db.CatalogChanges.Any(c => c.OperationId == o.Id && c.RootId == root));
        }

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var term = filter.Search.Trim();
            query = query.Where(o => (o.UserName != null && o.UserName.Contains(term)) || (o.FileName != null && o.FileName.Contains(term))
                || db.CatalogChanges.Any(c => c.OperationId == o.Id && (c.RootLabel.Contains(term) || c.Label.Contains(term))));
        }

        var total = await query.CountAsync(cancellationToken);
        var rows = await query.OrderByDescending(o => o.OccurredOnUtc).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken);
        var ids = rows.ConvertAll(o => o.Id);
        var counts = (await db.CatalogChanges.AsNoTracking().Where(c => ids.Contains(c.OperationId))
            .GroupBy(c => new { c.OperationId, Kind = c.Kind == CatalogChangeKind.Updated && c.AfterJson!.Contains(SoftDeleted) ? CatalogChangeKind.Deleted : c.Kind })
            .Select(g => new { g.Key.OperationId, g.Key.Kind, Count = g.Count() }).ToListAsync(cancellationToken))
            .ToDictionary(c => (c.OperationId, c.Kind), c => c.Count);
        var roots = (await db.CatalogChanges.AsNoTracking().Where(c => ids.Contains(c.OperationId))
            .GroupBy(c => new { c.OperationId, c.RootId }).Select(g => new { g.Key.OperationId, Label = g.Max(c => c.RootLabel)! }).ToListAsync(cancellationToken))
            .ToLookup(r => r.OperationId, r => r.Label);
        var restored = (await db.CatalogOperations.AsNoTracking().Where(o => o.RestoredOperationId != null && ids.Contains(o.RestoredOperationId.Value))
            .Select(o => o.RestoredOperationId!.Value).ToListAsync(cancellationToken)).ToHashSet();
        var unnamed = rows.Where(o => o.UserName is null && o.UserId is not null).Select(o => o.UserId!).Distinct().ToList();
        var names = unnamed.Count == 0 ? new Dictionary<string, string>() : await users.GetDisplayNamesAsync(unnamed, cancellationToken);

        return new PagedResult<CatalogOperationDto>(
            rows.ConvertAll(o =>
            {
                int Count(CatalogChangeKind kind) => counts.GetValueOrDefault((o.Id, kind));
                var labels = roots[o.Id].ToList();
                return new CatalogOperationDto(
                    o.Id, o.Source, o.Name, o.UserName ?? (o.UserId is null ? null : names.GetValueOrDefault(o.UserId)), o.OccurredOnUtc,
                    o.PackageJobId, o.FileName, o.RestoredOperationId, restored.Contains(o.Id),
                    Count(CatalogChangeKind.Created), Count(CatalogChangeKind.Updated), Count(CatalogChangeKind.Deleted),
                    labels.Count, labels.Where(l => l.Length > 0).Order(StringComparer.OrdinalIgnoreCase).Take(3).ToList());
            }),
            page, pageSize, total);
    }

    public async Task<PagedResult<CatalogChangeDto>> ChangesAsync(
        Guid operationId, Guid? rootId, int page, int pageSize, CancellationToken cancellationToken)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize <= 0 ? 50 : pageSize, 1, 200);
        var query = db.CatalogChanges.AsNoTracking().Where(c => c.OperationId == operationId && (rootId == null || c.RootId == rootId));
        var total = await query.CountAsync(cancellationToken);
        var rows = (await query.OrderBy(c => c.RootLabel).ThenBy(c => c.RootId).ThenBy(c => c.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken))
            .Where(c => CatalogHistoryModel.Types.ContainsKey(c.EntityType)).ToList();

        // A record created or deleted as a whole lists only the fields that hold something.
        var fields = rows.ConvertAll(c =>
        {
            JsonObject before = CatalogHistoryModel.Read(c.BeforeJson), after = CatalogHistoryModel.Read(c.AfterJson);
            return before.Select(p => p.Key).Union(after.Select(p => p.Key))
                .Where(n => n != "Id" && !CatalogHistoryModel.Stamps.Contains(n) && (before[n] is not null || after[n] is not null))
                .Select(n => (Type: CatalogHistoryModel.Types[c.EntityType], Name: n, Before: before[n], After: after[n])).ToList();
        });
        var names = await CatalogHistoryNames.LoadAsync(
            db, permissions, fields.SelectMany(f => f.SelectMany(x => new[] { (x.Type, x.Name, x.Before), (x.Type, x.Name, x.After) })), cancellationToken);
        return new PagedResult<CatalogChangeDto>(
            rows.Zip(fields).Select(x => new CatalogChangeDto(
                x.First.Id, x.First.RootType, x.First.RootId, x.First.RootLabel, x.First.EntityType, x.First.Label,
                x.First.Kind == CatalogChangeKind.Updated && x.First.AfterJson!.Contains(SoftDeleted, StringComparison.Ordinal) ? CatalogChangeKind.Deleted : x.First.Kind,
                x.Second.ConvertAll(f => new CatalogChangeFieldDto(f.Name, names.Show(f.Type, f.Name, f.Before), names.Show(f.Type, f.Name, f.After))))).ToList(),
            page, pageSize, total);
    }
}
