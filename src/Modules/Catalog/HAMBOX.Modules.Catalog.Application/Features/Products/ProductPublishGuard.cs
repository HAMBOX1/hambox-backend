using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Errors;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.SharedKernel.Results;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Application.Features.Products;

/// <summary>
/// The single "can this product be sold?" rule used by every path that makes a product Active
/// (publish, update-to-Active, create-as-Active, bulk publish) so a $0 or unbuyable product can't go live.
/// </summary>
public static class ProductPublishGuard
{
    /// <summary>Hard ceiling for any price a product or price adjustment may produce (USD).</summary>
    public const decimal MaxPrice = 10_000_000m;

    public static async Task<Result> CheckAsync(ICatalogDbContext db, Product product, CancellationToken cancellationToken)
    {
        // Publishing activates the product's variants, so any non-archived variant makes it sellable.
        var variants = await db.ProductVariants
            .AsNoTracking()
            .Where(v => v.ProductId == product.Id && !v.IsDeleted && v.Status != ProductVariantStatus.Archived)
            .ToListAsync(cancellationToken);

        var result = Check(product, variants.Select(v => v.PriceOverride));
        return result.IsSuccess && variants.Find(v => v.Status == ProductVariantStatus.Active && !CatalogLifecycle.HasPrice(v, product)) is { } free
            ? Result.Failure(CatalogErrors.ProductNotPublishableFreeVariant(free.Sku))
            : result;
    }

    /// <summary>The same rule for a caller that already has the prices of the product's non-archived variants.</summary>
    public static Result Check(Product product, IEnumerable<decimal?> prices)
    {
        var variantPrices = prices.ToList();
        if (variantPrices.Count == 0)
        {
            return Result.Failure(CatalogErrors.ProductNotPublishableNoVariant);
        }

        return product.Price > 0 || variantPrices.Any(price => price > 0)
            ? Result.Success()
            : Result.Failure(CatalogErrors.ProductNotPublishablePrice);
    }
}
