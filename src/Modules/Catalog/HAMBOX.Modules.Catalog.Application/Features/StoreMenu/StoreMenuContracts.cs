using HAMBOX.Modules.Catalog.Domain.Navigation;

namespace HAMBOX.Modules.Catalog.Application.Features.StoreMenu;

/// <summary>A menu entry a customer can use, everything about it already decided.</summary>
/// <param name="Kind">link, banner or brands (whose children are the brands).</param>
/// <param name="CategoryId">With <paramref name="Filters"/>: the products page this goes to.</param>
public sealed record StoreMenuNodeDto(
    string Id,
    string Kind,
    string LabelEn,
    string LabelAr,
    string? TextEn,
    string? TextAr,
    string? ImageUrl,
    string? BackgroundColor,
    string? TextColor,
    Guid? CategoryId,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? Filters,
    string? Url,
    string? OpensTab,
    IReadOnlyList<StoreMenuNodeDto> Children);

public sealed record StoreMenuTabDto(string Key, IReadOnlyList<StoreMenuNodeDto> Items);

/// <summary>The store's menu. Tabs with nothing to show are left out; no tabs at all means the store has no menu yet.</summary>
public sealed record StoreMenuDto(IReadOnlyList<StoreMenuTabDto> Tabs, IReadOnlyList<StoreMenuNodeDto> Service);

/// <summary>Why customers do not see an entry, or do not see all of it.</summary>
public enum StoreMenuProblem
{
    None = 0,

    /// <summary>Goes nowhere and holds nothing.</summary>
    NoTarget,
    CategoryMissing,

    /// <summary>The category, or one above it, is inactive or a draft.</summary>
    CategoryInactive,

    /// <summary>Nothing published there.</summary>
    Empty,

    /// <summary>A filter it chooses, or the brands filter, is not in the library, is switched off or does not apply to that category.</summary>
    FilterMissing,

    /// <summary>The tab it opens has nothing to show.</summary>
    TabEmpty,
}

public sealed record StoreMenuItemInput(Guid Id, string Tab, Guid? ParentId, StoreMenuItemContent Content);

/// <param name="ProductCount">How many published products it leads to; null when it does not lead to products.</param>
public sealed record StoreMenuItemStateDto(Guid Id, bool IsShown, StoreMenuProblem Problem, int? ProductCount);

/// <summary>The menu as the admin edits it, in order: each item after its parent and its earlier siblings.</summary>
/// <param name="Version">Given back on saving, so nobody overwrites what someone else saved meanwhile.</param>
public sealed record StoreMenuEditorDto(string Version, IReadOnlyList<StoreMenuItemInput> Items, IReadOnlyList<StoreMenuItemStateDto> States, StoreMenuDto Preview);
