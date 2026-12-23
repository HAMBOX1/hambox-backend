using System.Text.RegularExpressions;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Domain.Navigation;
using HAMBOX.SharedKernel.Errors;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace HAMBOX.Modules.Catalog.Application.Features.StoreMenu;

/// <summary>What customers see.</summary>
public sealed record GetStoreMenuQuery : IRequest<Result<StoreMenuDto>>;

internal sealed class GetStoreMenuQueryHandler(ICatalogDbContext db, IMemoryCache cache) : IRequestHandler<GetStoreMenuQuery, Result<StoreMenuDto>>
{
    public async Task<Result<StoreMenuDto>> Handle(GetStoreMenuQuery request, CancellationToken cancellationToken)
    {
        var items = await db.StoreMenuItems.AsNoTracking().ToListAsync(cancellationToken);
        return Result.Success((await StoreMenuBuilder.BuildAsync(db, items, cache, DateTimeOffset.UtcNow, cancellationToken)).Menu);
    }
}

/// <summary>The whole menu for the admin, with the reason an entry is not shown.</summary>
public sealed record GetStoreMenuEditorQuery : IRequest<Result<StoreMenuEditorDto>>;

internal sealed class GetStoreMenuEditorQueryHandler(ICatalogDbContext db) : IRequestHandler<GetStoreMenuEditorQuery, Result<StoreMenuEditorDto>>
{
    public async Task<Result<StoreMenuEditorDto>> Handle(GetStoreMenuEditorQuery request, CancellationToken cancellationToken) =>
        Result.Success(await StoreMenuEditing.DescribeAsync(db, await db.StoreMenuItems.AsNoTracking().ToListAsync(cancellationToken), cancellationToken));
}

/// <summary>What an unsaved menu would show. Saves nothing.</summary>
public sealed record PreviewStoreMenuQuery(IReadOnlyList<StoreMenuItemInput> Items) : IRequest<Result<StoreMenuEditorDto>>;

internal sealed class PreviewStoreMenuQueryHandler(ICatalogDbContext db) : IRequestHandler<PreviewStoreMenuQuery, Result<StoreMenuEditorDto>>
{
    public async Task<Result<StoreMenuEditorDto>> Handle(PreviewStoreMenuQuery request, CancellationToken cancellationToken)
    {
        if (StoreMenuEditing.Check(request.Items) is { } error)
        {
            return Result.Failure<StoreMenuEditorDto>(error);
        }

        var items = StoreMenuEditing.InOrder(request.Items).Select(i => StoreMenuItem.Create(i.Input.Id, i.Input.Tab, i.Input.ParentId, i.Order, i.Input.Content)).ToList();
        return Result.Success(await StoreMenuEditing.DescribeAsync(db, items, cancellationToken));
    }
}

/// <summary>The approved menu, linked to this store's categories where they are recognised. Saves nothing: the admin looks it over first.</summary>
public sealed record GetApprovedStoreMenuQuery : IRequest<Result<StoreMenuEditorDto>>;

internal sealed class GetApprovedStoreMenuQueryHandler(ICatalogDbContext db) : IRequestHandler<GetApprovedStoreMenuQuery, Result<StoreMenuEditorDto>>
{
    public async Task<Result<StoreMenuEditorDto>> Handle(GetApprovedStoreMenuQuery request, CancellationToken cancellationToken) =>
        Result.Success(await StoreMenuEditing.DescribeAsync(db, await ApprovedStoreMenu.LinkAsync(db, cancellationToken), cancellationToken));
}

/// <summary>Saves the whole menu: what is missing from <paramref name="Items"/> is removed. Order is the order given.</summary>
public sealed record SaveStoreMenuCommand(string Version, IReadOnlyList<StoreMenuItemInput> Items) : IRequest<Result<StoreMenuEditorDto>>;

internal sealed class SaveStoreMenuCommandHandler(ICatalogDbContext db) : IRequestHandler<SaveStoreMenuCommand, Result<StoreMenuEditorDto>>
{
    public async Task<Result<StoreMenuEditorDto>> Handle(SaveStoreMenuCommand request, CancellationToken cancellationToken)
    {
        if (StoreMenuEditing.Check(request.Items) is { } error)
        {
            return Result.Failure<StoreMenuEditorDto>(error);
        }

        var saved = await db.StoreMenuItems.ToDictionaryAsync(i => i.Id, cancellationToken);
        if (StoreMenuBuilder.Version(saved.Values) != request.Version)
        {
            return Result.Failure<StoreMenuEditorDto>(StoreMenuErrors.ChangedMeanwhile);
        }

        var categoryIds = request.Items.Select(i => i.Content.CategoryId).OfType<Guid>().Distinct().ToList();
        var known = (await db.Categories.AsNoTracking().Where(c => categoryIds.Contains(c.Id)).Select(c => c.Id).ToListAsync(cancellationToken)).ToHashSet();
        foreach (var input in request.Items)
        {
            // A link whose category was deleted since may stay (it is hidden and flagged), but a new one must be real.
            if (input.Content.CategoryId is { } category && !known.Contains(category) && saved.GetValueOrDefault(input.Id)?.CategoryId != category)
            {
                return Result.Failure<StoreMenuEditorDto>(StoreMenuErrors.Of(input, "its category does not exist"));
            }
        }

        foreach (var (input, order) in StoreMenuEditing.InOrder(request.Items))
        {
            if (saved.Remove(input.Id, out var item))
            {
                item.Place(input.Tab, input.ParentId, order);
                item.Update(input.Content);
            }
            else
            {
                db.StoreMenuItems.Add(StoreMenuItem.Create(input.Id, input.Tab, input.ParentId, order, input.Content));
            }
        }

        db.StoreMenuItems.RemoveRange(saved.Values);
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success(await StoreMenuEditing.DescribeAsync(db, await db.StoreMenuItems.AsNoTracking().ToListAsync(cancellationToken), cancellationToken));
    }
}

public static class StoreMenuErrors
{
    public static readonly Error ChangedMeanwhile = new("StoreMenu.Changed", "Someone else changed the menu while you were editing it. Reload the page to see their version, then make your changes again.");

    internal static Error Of(StoreMenuItemInput item, string problem) =>
        new("StoreMenu.Invalid", $"\"{item.Content.LabelEn ?? item.Content.LabelAr ?? "Menu item"}\": {problem}.");
}

internal static partial class StoreMenuEditing
{
    /// <summary>Tab › item › item › item: as deep as the approved menu goes.</summary>
    private const int MaxDepth = 3;
    private const int MaxItems = 500;

    public static async Task<StoreMenuEditorDto> DescribeAsync(ICatalogDbContext db, IReadOnlyList<StoreMenuItem> items, CancellationToken cancellationToken)
    {
        var (menu, states) = await StoreMenuBuilder.BuildAsync(db, items, null, DateTimeOffset.UtcNow, cancellationToken);
        var rows = items.OrderBy(i => i.SortOrder).ToLookup(i => (i.Tab, i.ParentId));
        IEnumerable<StoreMenuItem> Below(string tab, Guid? parent) => rows[(tab, parent)].SelectMany(i => Below(tab, i.Id).Prepend(i));
        return new StoreMenuEditorDto(
            StoreMenuBuilder.Version(items),
            StoreMenuItem.Tabs.SelectMany(t => Below(t, null)).Select(i => new StoreMenuItemInput(i.Id, i.Tab, i.ParentId, new StoreMenuItemContent(
                i.Kind, i.LabelEn, i.LabelAr, i.TextEn, i.TextAr, i.ImageUrl, i.BackgroundColor, i.TextColor, i.CategoryId, i.GetFilters(), i.Url,
                i.OpensTab, i.FilterKey, i.IsVisible, i.StartsOnUtc, i.EndsOnUtc))).ToList(),
            states.Values.ToList(),
            menu);
    }

    /// <summary>Each item with its place among its siblings.</summary>
    public static IEnumerable<(StoreMenuItemInput Input, int Order)> InOrder(IReadOnlyList<StoreMenuItemInput> items) =>
        items.GroupBy(i => (i.Tab, i.ParentId)).SelectMany(g => g.Select((input, order) => (input, order)));

    public static Error? Check(IReadOnlyList<StoreMenuItemInput> items)
    {
        if (items.Count > MaxItems)
        {
            return new Error("StoreMenu.Invalid", $"A menu can have up to {MaxItems} items.");
        }

        if (items.Any(i => i.Id == Guid.Empty || i.Content is null) || items.DistinctBy(i => i.Id).Count() != items.Count)
        {
            return new Error("StoreMenu.Invalid", "Every menu item needs an id of its own.");
        }

        var byId = items.ToDictionary(i => i.Id);
        foreach (var item in items)
        {
            if (Problem(item, byId) is { } problem)
            {
                return StoreMenuErrors.Of(item, problem);
            }
        }

        return items.Count(i => i.Content.Kind == StoreMenuItemKind.Brands) > 1 ? new Error("StoreMenu.Invalid", "The menu can have one brands list.") : null;
    }

    private static string? Problem(StoreMenuItemInput item, IReadOnlyDictionary<Guid, StoreMenuItemInput> byId)
    {
        var content = item.Content;
        if (!StoreMenuItem.Tabs.Contains(item.Tab))
        {
            return "it is in an unknown tab";
        }

        var depth = 1;
        for (var at = item; at.ParentId is { } parentId; depth++)
        {
            if (!byId.TryGetValue(parentId, out var parent) || parent.Tab != item.Tab)
            {
                return "the item it is under is not in the same tab";
            }

            if (parent.Content.Kind != StoreMenuItemKind.Link)
            {
                return "a banner or a brands list cannot hold other items";
            }

            if (depth >= MaxDepth)
            {
                return $"the menu goes {MaxDepth} levels deep at most";
            }

            at = parent;
        }

        if (!Enum.IsDefined(content.Kind))
        {
            return "its kind is unknown";
        }

        var hasTarget = content.CategoryId is not null || content.Filters is { Count: > 0 };
        var goesTo = (hasTarget ? 1 : 0) + (string.IsNullOrWhiteSpace(content.Url) ? 0 : 1) + (string.IsNullOrWhiteSpace(content.OpensTab) ? 0 : 1);
        if (goesTo > 1)
        {
            return "it can only go to one place";
        }

        if (content.Kind == StoreMenuItemKind.Brands)
        {
            return item.Tab == StoreMenuItem.BrandsTab && item.ParentId is null
                ? goesTo > 0 ? "a brands list does not go anywhere itself" : null
                : "a brands list belongs at the top of the Brands tab";
        }

        if (string.IsNullOrWhiteSpace(content.LabelEn) && string.IsNullOrWhiteSpace(content.LabelAr) && content.CategoryId is null
            && !(content.Kind == StoreMenuItemKind.Banner && !string.IsNullOrWhiteSpace(content.ImageUrl)))
        {
            return "it needs a name";
        }

        if (content.LabelEn?.Trim().Length > 120 || content.LabelAr?.Trim().Length > 120 || content.TextEn?.Trim().Length > 300 || content.TextAr?.Trim().Length > 300)
        {
            return "a name can have up to 120 letters, and the text under it up to 300";
        }

        if (!IsSafe(content.Url, 1000))
        {
            return "the link must be a page of this store such as /products, or a full https:// address";
        }

        if (!IsSafe(content.ImageUrl, 500))
        {
            return "the picture must be an uploaded file or a full https:// address";
        }

        if (content.OpensTab is { Length: > 0 } opens && (opens == item.Tab || opens == StoreMenuItem.ServiceTab || !StoreMenuItem.Tabs.Contains(opens)))
        {
            return "it must open another tab of the menu";
        }

        if (!IsColor(content.BackgroundColor) || !IsColor(content.TextColor))
        {
            return "a colour looks like #1A2B3C";
        }

        if (content.Filters?.Any(f => string.IsNullOrWhiteSpace(f.Key) || f.Value is null || f.Value.Count == 0 || f.Value.Any(string.IsNullOrWhiteSpace)) == true)
        {
            return "a filter it chooses has no value";
        }

        return content.EndsOnUtc <= content.StartsOnUtc ? "it ends before it starts" : null;
    }

    /// <summary>A path of this site, or https. A browser reads "//" and "/\" as another site.</summary>
    private static bool IsSafe(string? url, int length)
    {
        var value = url?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return true;
        }

        return value.Length <= length && !value.Any(c => char.IsControl(c) || c == '\\')
            && (value.StartsWith('/')
                ? !value.StartsWith("//", StringComparison.Ordinal)
                : Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0);
    }

    private static bool IsColor(string? color) => string.IsNullOrWhiteSpace(color) || Color().IsMatch(color.Trim());

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex Color();
}
