namespace HAMBOX.Modules.Catalog.Application.Contracts;

/// <summary>
/// Represents a product in the catalog.
/// </summary>
/// <param name="Id">The unique identifier.</param>
/// <param name="NameAr">The product name in Arabic.</param>
/// <param name="NameEn">The product name in English.</param>
/// <param name="DescriptionAr">The product description in Arabic.</param>
/// <param name="DescriptionEn">The product description in English.</param>
/// <param name="Price">The product price.</param>
/// <param name="Status">The product status.</param>
/// <param name="CategoryId">The primary category identifier.</param>
/// <param name="CategoryName">The primary category name (English).</param>
/// <param name="CategoryNameAr">The primary category name (Arabic).</param>
/// <param name="AdditionalCategoryIds">The identifiers of additional (non-primary) categories this product is cross-listed under.</param>
/// <param name="CollectionIds">The identifiers of the internal, owner-only collections this product is organized under.</param>
/// <param name="PrimaryImageUrl">The URL of the primary image, if any.</param>
/// <param name="Images">The ordered product images. Populated on detail reads.</param>
/// <param name="CreatedOnUtc">When the product was created.</param>
/// <param name="AvailableStock">Total available inventory code count across all variants. Populated on list reads.</param>
/// <param name="CollectionIds">The identifiers of the internal, owner-only collections this product is organized under.</param>
/// <param name="DisplayImageUrl">
/// The image to render for this product: its own image, else its category's image, else the
/// nearest ancestor category's image, else a placeholder — always non-null. Resolved server-side
/// via <see cref="Services.ProductDisplayImageResolver"/>; the frontend should never re-derive this.
/// </param>
/// <param name="DisplayImageSource">Where <see cref="DisplayImageUrl"/> came from — see <see cref="Services.ProductDisplayImageSource"/>.</param>
/// <param name="PublicReleaseOnUtc">Null if already public; otherwise the date it becomes public to non-members (Early Access membership benefit).</param>
/// <param name="IsMembersOnly">True if the product is restricted to one or more membership plans (Exclusive Products benefit), regardless of the current viewer.</param>
/// <param name="CanPurchase">True if the current viewer may purchase this product right now (both membership-restriction and release-date gates satisfied).</param>
/// <param name="RequiredPlanNames">When <see cref="IsMembersOnly"/> is true, the plan(s) that grant access — used for the upgrade CTA.</param>
/// <param name="LastEditedByName">The display name (email) of the admin who last edited this product's own fields, if ever edited since creation.</param>
/// <param name="LastEditedOnUtc">When the product was last edited by an admin, if ever edited since creation.</param>
/// <param name="HasChatDeliveryVariant">True if at least one of this product's variants is <see cref="Domain.Enums.FulfillmentMode.ChatDelivery"/> — delivered manually over a support chat rather than an instant digital code. Populated on list reads.</param>
/// <param name="VariantCount">Number of non-deleted variants this product has. Populated on list reads — drives whether the catalog list's one-click "set as On-Delivery" action is offered (only for 0 or 1 variant; more than that is configured per-variant instead).</param>
/// <param name="PendingMergeIntoProductId">The identifier of the product this one is parked as a duplicate of, pending promotion to a variant, if any. See the Merge Products feature.</param>
/// <param name="PendingMergeIntoProductName">The English name of <see cref="PendingMergeIntoProductId"/>'s product, for display, if any.</param>
/// <param name="IsFavorite">Admin-only bookmark for quickly finding this product again — always false for anonymous/storefront callers, never shown to customers.</param>
/// <param name="CategoryDescriptionHtml">The primary category's own customer-facing instructions (set via the admin category form's "Customer instructions" field), if any — shown alongside this product's details. Populated on detail reads only.</param>
/// <param name="IsParentProduct">True when the admin marked this product as a parent: the storefront shows its lowest variant price and an "Explore options" button instead of its own price, stock and Add to cart.</param>
/// <param name="RepresentativeSku">The lowest-<c>SortOrder</c> non-deleted variant's SKU, for display only (there is no "default variant" concept) — null if the product has no variants. Admin-only, like <see cref="PriceTiers"/>; populated on list reads.</param>
/// <param name="MatchingVariantIds">Storefront list only: the variants that answer the customer's filters, whose price the card shows. Null when no filter asks anything of the variants.</param>
public sealed record ProductDto(
    Guid Id,
    string NameAr,
    string NameEn,
    string DescriptionAr,
    string DescriptionEn,
    decimal Price,
    string Status,
    Guid CategoryId,
    string CategoryName,
    string CategoryNameAr,
    IReadOnlyList<Guid> AdditionalCategoryIds,
    string? PrimaryImageUrl,
    IReadOnlyList<ProductImageDto>? Images,
    DateTimeOffset CreatedOnUtc,
    int AvailableStock = 0,
    IReadOnlyList<Guid>? CollectionIds = null,
    string DisplayImageUrl = Services.ProductDisplayImageResolver.PlaceholderImageUrl,
    string DisplayImageSource = Services.ProductDisplayImageSource.Placeholder,
    DateTime? PublicReleaseOnUtc = null,
    bool IsMembersOnly = false,
    bool CanPurchase = true,
    IReadOnlyList<string>? RequiredPlanNames = null,
    string? LastEditedByName = null,
    DateTimeOffset? LastEditedOnUtc = null,
    bool HasChatDeliveryVariant = false,
    int VariantCount = 0,
    Guid? PendingMergeIntoProductId = null,
    string? PendingMergeIntoProductName = null,
    bool IsFavorite = false,
    string? CategoryDescriptionHtml = null,
    ProductPriceTiersDto? PriceTiers = null,
    string? RepresentativeSku = null,
    string? BadgeTextEn = null,
    string? BadgeTextAr = null,
    string? UsageInstructionsHtml = null,
    string? BadgeColor = null,
    bool IsParentProduct = false,
    string? AdditionalDescriptionEn = null,
    string? AdditionalDescriptionAr = null,
    IReadOnlyList<Guid>? MatchingVariantIds = null);

/// <summary>
/// Admin-only price overview across a product's variants (min–max; equal when there is a single price) so the
/// catalog list can show cost / sale / member prices without opening each product. Never populated for
/// anonymous/storefront callers — cost in particular must not leak.
/// </summary>
/// <param name="SaleMin">The Normal price (what a variant sells at outside a sale); the name predates the Sale price, which is <paramref name="PromoMin"/>.</param>
/// <param name="BasePrice">The product's own price, before any supplier-derived price replaces it in the list.</param>
/// <param name="PromoDatesVary">The variants' sales do not all run over the same dates.</param>
/// <param name="MarginMin">Margins are (price − cost) / price in percent, worked out variant by variant; null without ViewCosts.</param>
public sealed record ProductPriceTiersDto(
    decimal? CostMin,
    decimal? CostMax,
    decimal? SaleMin,
    decimal? SaleMax,
    decimal? MemberMin,
    decimal? MemberMax,
    decimal? BasePrice = null,
    decimal? PromoMin = null,
    decimal? PromoMax = null,
    DateTimeOffset? PromoStartsOn = null,
    DateTimeOffset? PromoEndsOn = null,
    bool PromoDatesVary = false,
    decimal? CompareMin = null,
    decimal? CompareMax = null,
    decimal? MarginMin = null,
    decimal? MarginMax = null,
    decimal? PromoMarginMin = null,
    decimal? PromoMarginMax = null,
    decimal? MemberMarginMin = null,
    decimal? MemberMarginMax = null);
