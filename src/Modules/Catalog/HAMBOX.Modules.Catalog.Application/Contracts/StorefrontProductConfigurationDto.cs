namespace HAMBOX.Modules.Catalog.Application.Contracts;

public sealed record StorefrontProductConfigurationDto(
    Guid ProductId,
    decimal BasePrice,
    IReadOnlyList<ProductOptionGroupDto> OptionGroups,
    IReadOnlyList<StorefrontVariantDto> Variants,
    bool ShowLowStockBadge = true,
    bool ShowLowStockMessage = true);

public sealed record StorefrontVariantDto(
    Guid Id,
    string Sku,
    decimal Price,
    decimal? ComparePrice,
    int AvailableStock,
    bool IsLowStock,
    bool IsOutOfStock,
    IReadOnlyList<Guid> OptionIds,
    bool IsCompleteCombination,
    string? DescriptionHtml = null,
    bool ShowDescriptionInline = false,
    string? DescriptionHtmlAr = null,
    string? NameEn = null,
    string? NameAr = null,
    string? DescriptionEn = null,
    string? DescriptionAr = null,
    string? ImageUrl = null);
