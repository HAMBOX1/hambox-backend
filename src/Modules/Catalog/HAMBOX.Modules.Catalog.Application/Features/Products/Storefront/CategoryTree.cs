using HAMBOX.Modules.Catalog.Application.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Application.Features.Products.Storefront;

/// <summary>Who is above and below each category.</summary>
internal sealed class CategoryTree(IReadOnlyDictionary<Guid, Guid?> parents)
{
    private readonly ILookup<Guid, Guid> children = parents.Where(p => p.Value is not null).ToLookup(p => p.Value!.Value, p => p.Key);

    public static async Task<CategoryTree> LoadAsync(ICatalogDbContext db, CancellationToken cancellationToken) =>
        new(await db.Categories.AsNoTracking().Select(c => new { c.Id, c.ParentId }).ToDictionaryAsync(c => c.Id, c => c.ParentId, cancellationToken));

    /// <summary>The category and everything below it.</summary>
    public IReadOnlyList<Guid> Descendants(Guid id)
    {
        var all = new List<Guid> { id };
        for (var i = 0; i < all.Count; i++)
        {
            all.AddRange(children[all[i]].Where(c => !all.Contains(c)));
        }

        return all;
    }

    /// <summary>The category and everything above it, nearest first.</summary>
    public IReadOnlyList<Guid> Chain(Guid id)
    {
        var chain = new List<Guid>();
        for (Guid? current = id; current is { } at && !chain.Contains(at); current = parents.GetValueOrDefault(at))
        {
            chain.Add(at);
        }

        return chain;
    }

    /// <summary>The chosen categories without those that have another chosen one below them.</summary>
    public IReadOnlyList<Guid> Deepest(IReadOnlyCollection<Guid> chosen)
    {
        var above = chosen.SelectMany(id => Chain(id).Skip(1)).ToHashSet();
        return chosen.Distinct().Where(id => !above.Contains(id)).ToList();
    }
}
