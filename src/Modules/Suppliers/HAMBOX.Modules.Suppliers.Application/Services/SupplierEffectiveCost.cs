using HAMBOX.Modules.Suppliers.Domain.Suppliers;

namespace HAMBOX.Modules.Suppliers.Application.Services;

/// <summary>
/// The cost used to compare suppliers and to price a product. The buying price typed on the link, unless the supplier is set to
/// use its own reported price and we hold a usable one for exactly this supplier product.
/// </summary>
/// <remarks>Never used for the purchase itself: the number sent there is the typed one, which some suppliers read as the card's face value.</remarks>
public static class SupplierEffectiveCost
{
    public static (decimal Amount, string Currency, bool IsLive) Resolve(
        bool useLiveCost, SupplierProductMapping mapping, SupplierProductAvailability? availability, Func<string, bool> hasRate) =>
        useLiveCost
        && availability is { LiveCost: > 0, LiveCostCurrency: { } currency }
        && string.Equals(availability.ExternalProductId, mapping.ExternalProductId, StringComparison.Ordinal)
        && hasRate(currency)
            ? (availability.LiveCost.Value, currency, true)
            : (mapping.BuyingPrice, mapping.Currency, false);
}
