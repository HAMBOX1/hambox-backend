using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;

namespace HAMBOX.Modules.Catalog.Application.Features.Products;

/// <summary>
/// The one rule for putting a variant on sale, whoever asks (its own switch, publishing its product, bulk edit): a variant that
/// would sell for nothing stays off.
/// </summary>
public static class CatalogLifecycle
{
    /// <summary>A supplier-delivered variant may take its price from the supplier, so having none of its own is fine.</summary>
    public static bool HasPrice(ProductVariant variant, Product product) =>
        (variant.PriceOverride ?? product.Price) > 0 || variant.FulfillmentMode is FulfillmentMode.SupplierFirst or FulfillmentMode.SupplierOnly;

    /// <summary>Switches on the drafts of a product going live, and returns the ones that can't be sold yet.</summary>
    public static IReadOnlyList<ProductVariant> ActivateDrafts(Product product, IEnumerable<ProductVariant> variants)
    {
        var left = new List<ProductVariant>();
        foreach (var variant in variants.Where(v => v.Status == ProductVariantStatus.Draft))
        {
            if (HasPrice(variant, product))
            {
                variant.Activate();
            }
            else
            {
                left.Add(variant);
            }
        }

        return left;
    }
}
