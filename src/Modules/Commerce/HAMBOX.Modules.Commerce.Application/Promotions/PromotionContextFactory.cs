using HAMBOX.Application.Abstractions;
using HAMBOX.Modules.Commerce.Application.Abstractions;
using HAMBOX.Modules.Commerce.Application.Memberships;
using HAMBOX.Modules.Commerce.Application.Memberships.Models;
using HAMBOX.Modules.Commerce.Application.Promotions.Models;
using HAMBOX.Modules.Commerce.Domain.Carts;
using HAMBOX.Modules.Commerce.Domain.Memberships;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Domain.Products;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Commerce.Application.Promotions;

/// <summary>
/// Builds promotion evaluation context from cart state.
/// </summary>
internal static class PromotionContextFactory
{
    public static IReadOnlyList<PromotionCartLine> BuildLines(
        IEnumerable<CartItem> items,
        IReadOnlyDictionary<Guid, Product> products,
        IReadOnlyDictionary<Guid, Guid>? variantCategories = null) =>
        items.Select(item =>
        {
            products.TryGetValue(item.ProductId, out var product);
            return new PromotionCartLine(
                item.ProductId,
                item.ProductVariantId is { } id && variantCategories?.TryGetValue(id, out var own) == true ? own : product?.CategoryId,
                item.Quantity,
                item.UnitPrice);
        }).ToList();

    public static async Task<PromotionEvaluationContext> CreateAsync(
        ICommerceDbContext dbContext,
        IMembershipEngine membershipEngine,
        ShoppingCart cart,
        IReadOnlyDictionary<Guid, Product> products,
        bool isAuthenticated,
        string? userId,
        string? countryCode,
        CancellationToken cancellationToken,
        decimal? taxRateOverridePercent = null,
        ICatalogDbContext? catalog = null)
    {
        // A variant with a category of its own gets that category's promotions, not its product's.
        var variantIds = cart.Items.Where(i => i.ProductVariantId.HasValue).Select(i => i.ProductVariantId!.Value).ToList();
        var variantCategories = catalog is null || variantIds.Count == 0
            ? null
            : await catalog.ProductVariants.AsNoTracking().Where(v => v.CategoryId != null && variantIds.Contains(v.Id))
                .ToDictionaryAsync(v => v.Id, v => v.CategoryId!.Value, cancellationToken);

        var isFirstPurchase = userId is null
            ? true
            : !await dbContext.Orders.AnyAsync(o => o.UserId == userId, cancellationToken);

        var membership = isAuthenticated && userId is not null
            ? await membershipEngine.ResolveAsync(userId, cancellationToken)
            : MembershipSnapshot.None;

        return new PromotionEvaluationContext(
            BuildLines(cart.Items, products, variantCategories),
            userId,
            countryCode,
            isAuthenticated,
            isFirstPurchase,
            cart.AppliedCouponCode,
            membership,
            DateTime.UtcNow,
            taxRateOverridePercent);
    }
}
