using System.Text.Json;
using HAMBOX.Domain.Entities;

namespace HAMBOX.Modules.Catalog.Domain.Navigation;

public enum StoreMenuItemKind
{
    /// <summary>Goes somewhere, holds other items, or both.</summary>
    Link = 0,

    /// <summary>A promotional block with a picture or colours, anywhere between the other items.</summary>
    Banner = 1,

    /// <summary>The A–Z list of brands: every value of one library filter that has something on sale.</summary>
    Brands = 2,
}

/// <summary>What the admin may set on a menu item.</summary>
/// <param name="CategoryId">Goes to this category...</param>
/// <param name="Filters">...with these filter values already chosen (filter key to values).</param>
/// <param name="OpensTab">Opens another tab of the menu instead of going anywhere.</param>
/// <param name="FilterKey">For <see cref="StoreMenuItemKind.Brands"/>: the library filter that holds the brands.</param>
public sealed record StoreMenuItemContent(
    StoreMenuItemKind Kind = StoreMenuItemKind.Link,
    string? LabelEn = null,
    string? LabelAr = null,
    string? TextEn = null,
    string? TextAr = null,
    string? ImageUrl = null,
    string? BackgroundColor = null,
    string? TextColor = null,
    Guid? CategoryId = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? Filters = null,
    string? Url = null,
    string? OpensTab = null,
    string? FilterKey = null,
    bool IsVisible = true,
    DateTimeOffset? StartsOnUtc = null,
    DateTimeOffset? EndsOnUtc = null);

/// <summary>
/// One entry of the store's menu. The menu only points at the catalog: moving, renaming or removing an entry never touches a
/// category or a product, and the same product can be reached through as many entries as the admin likes.
/// </summary>
public sealed class StoreMenuItem : Entity
{
    public const string CategoriesTab = "categories";
    public const string PlatformsTab = "platforms";
    public const string BrandsTab = "brands";

    /// <summary>Shown under whichever tab is open (Support).</summary>
    public const string ServiceTab = "service";

    public static readonly IReadOnlyList<string> Tabs = [CategoriesTab, PlatformsTab, BrandsTab, ServiceTab];

    private StoreMenuItem()
    {
    }

    private StoreMenuItem(Guid id)
        : base(id)
    {
    }

    public string Tab { get; private set; } = CategoriesTab;

    public Guid? ParentId { get; private set; }

    /// <summary>Order among the items of the same tab and parent.</summary>
    public int SortOrder { get; private set; }

    public StoreMenuItemKind Kind { get; private set; }

    /// <summary>Empty for a category link that follows the category's own name.</summary>
    public string? LabelEn { get; private set; }

    public string? LabelAr { get; private set; }

    /// <summary>A second line, for banners.</summary>
    public string? TextEn { get; private set; }

    public string? TextAr { get; private set; }

    /// <summary>The icon beside a link, or the picture of a banner.</summary>
    public string? ImageUrl { get; private set; }

    public string? BackgroundColor { get; private set; }

    public string? TextColor { get; private set; }

    public Guid? CategoryId { get; private set; }

    /// <summary>JSON object: filter key to an array of values.</summary>
    public string? Filters { get; private set; }

    public string? Url { get; private set; }

    public string? OpensTab { get; private set; }

    public string? FilterKey { get; private set; }

    public bool IsVisible { get; private set; } = true;

    public DateTimeOffset? StartsOnUtc { get; private set; }

    public DateTimeOffset? EndsOnUtc { get; private set; }

    public IReadOnlyDictionary<string, IReadOnlyList<string>> GetFilters() =>
        string.IsNullOrWhiteSpace(Filters) ? new Dictionary<string, IReadOnlyList<string>>() : JsonSerializer.Deserialize<Dictionary<string, IReadOnlyList<string>>>(Filters) ?? [];

    public static StoreMenuItem Create(Guid id, string tab, Guid? parentId, int sortOrder, StoreMenuItemContent content)
    {
        var item = new StoreMenuItem(id);
        item.Place(tab, parentId, sortOrder);
        item.Update(content);
        return item;
    }

    public void Place(string tab, Guid? parentId, int sortOrder) => (Tab, ParentId, SortOrder) = (tab, parentId, sortOrder);

    public void Update(StoreMenuItemContent content)
    {
        Kind = content.Kind;
        LabelEn = Clean(content.LabelEn);
        LabelAr = Clean(content.LabelAr);
        TextEn = Clean(content.TextEn);
        TextAr = Clean(content.TextAr);
        ImageUrl = Clean(content.ImageUrl);
        BackgroundColor = Clean(content.BackgroundColor);
        TextColor = Clean(content.TextColor);
        CategoryId = content.CategoryId;
        Filters = content.Filters is { Count: > 0 } filters
            ? JsonSerializer.Serialize(filters.Where(f => f.Value.Count > 0).OrderBy(f => f.Key, StringComparer.Ordinal).ToDictionary(f => f.Key.Trim().ToLowerInvariant(), f => f.Value))
            : null;
        Url = Clean(content.Url);
        OpensTab = Clean(content.OpensTab);
        FilterKey = Clean(content.FilterKey)?.ToLowerInvariant();
        IsVisible = content.IsVisible;
        StartsOnUtc = content.StartsOnUtc;
        EndsOnUtc = content.EndsOnUtc;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
