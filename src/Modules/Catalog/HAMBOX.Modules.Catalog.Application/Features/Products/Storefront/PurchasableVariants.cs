using HAMBOX.Application.Fulfillment;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Application.Features.Products.Storefront;

/// <summary>Which variants a customer could put in the cart right now, by the same rules as the product cards (stock, suppliers, complete options).</summary>
internal static class PurchasableVariants
{
    public static async Task<IReadOnlyCollection<Guid>> FindAsync(
        ICatalogDbContext db, IInventoryEngine inventory, IFulfillmentRouter router, IQueryable<Product> products, CancellationToken cancellationToken)
    {
        var variants = await ProductOffers.OnSale(db)
            .Where(v => products.Any(p => p.Id == v.ProductId))
            .Select(v => new { v.Id, v.ProductId, v.FulfillmentMode, Options = v.SelectedOptions.Select(o => o.OptionId).ToList() })
            .ToListAsync(cancellationToken);
        if (variants.Count == 0)
        {
            return [];
        }

        var ids = variants.Select(v => v.Id).ToList();
        var stock = await inventory.GetVariantStockBulkAsync(ids, cancellationToken);
        var readiness = await router.GetReadinessBulkAsync(ids, cancellationToken);
        var available = variants
            .Where(v => FulfillmentAvailability.IsAvailable(
                v.FulfillmentMode,
                stock.TryGetValue(v.Id, out var s) && s.Available > 0,
                readiness.TryGetValue(v.Id, out var r) && r.SupplierReady))
            .ToList();

        var productIds = available.Select(v => v.ProductId).Distinct().ToList();
        var groups = (await db.ProductOptionGroups.AsNoTracking().Include(g => g.Options)
                .Where(g => productIds.Contains(g.ProductId))
                .ToListAsync(cancellationToken))
            .GroupBy(g => g.ProductId)
            .ToDictionary(g => g.Key, g => g.ToList());
        var complete = groups.ToDictionary(g => g.Key, g => VariantCombinationHelper.BuildValidCombinationKeys(g.Value));
        return available
            .Where(v => !groups.TryGetValue(v.ProductId, out var own) || VariantCombinationHelper.IsCompleteCombination(v.Options, complete[v.ProductId], own))
            .Select(v => v.Id)
            .ToList();
    }
}
