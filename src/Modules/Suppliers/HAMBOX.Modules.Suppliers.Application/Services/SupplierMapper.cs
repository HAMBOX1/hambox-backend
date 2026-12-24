using HAMBOX.Modules.Suppliers.Application.Abstractions;
using HAMBOX.Modules.Suppliers.Application.Contracts;
using HAMBOX.Modules.Suppliers.Domain.Suppliers;

namespace HAMBOX.Modules.Suppliers.Application.Services;

public static class SupplierMapper
{
    public static SupplierListItemDto ToListItem(Supplier supplier) => new(
        supplier.Id,
        supplier.Name,
        supplier.Code,
        supplier.ProviderType,
        supplier.Status.ToString(),
        supplier.Priority,
        supplier.IsEnabled,
        supplier.BaseUrl,
        supplier.CreatedOnUtc);

    public static SupplierDetailDto ToDetail(Supplier supplier, bool reportsUnitCost = false) => new(
        supplier.Id,
        supplier.Name,
        supplier.Code,
        supplier.ProviderType,
        supplier.Status.ToString(),
        supplier.Priority,
        supplier.BaseUrl,
        supplier.AuthenticationType.ToString(),
        supplier.SettingsJson,
        supplier.Username,
        !string.IsNullOrEmpty(supplier.ApiKey),
        !string.IsNullOrEmpty(supplier.ApiSecret),
        !string.IsNullOrEmpty(supplier.Password),
        !string.IsNullOrEmpty(supplier.BearerToken),
        !string.IsNullOrEmpty(supplier.OAuthSettingsJson),
        supplier.SupportsInventorySync,
        supplier.SupportsPriceSync,
        supplier.SupportsReservations,
        supplier.SupportsOrderStatus,
        supplier.SupportsWebhooks,
        supplier.IsEnabled,
        supplier.CreatedOnUtc,
        supplier.ModifiedOnUtc,
        supplier.UseLiveCost,
        reportsUnitCost);

    public static SupplierFulfillmentChainCandidateDto ToFulfillmentChainCandidate(
        SupplierProductMapping mapping, Supplier supplier, bool providerRegistered) => new(
        mapping.Id,
        supplier.Id,
        supplier.Name,
        supplier.ProviderType,
        mapping.InternalProductVariantId is null ? "ProductWide" : "VariantSpecific",
        mapping.ExternalProductId,
        mapping.Priority,
        mapping.Status.ToString(),
        supplier.IsEnabled,
        supplier.HasCredentialsConfigured,
        providerRegistered,
        supplier.IsEnabled && supplier.HasCredentialsConfigured && providerRegistered);

    public static SupplierMappingDto ToMappingDto(
        SupplierProductMapping mapping,
        string? internalProductName = null,
        string? internalVariantSku = null,
        SupplierProductAvailability? availability = null,
        decimal? defaultMarginPercent = null,
        Guid? selectedMappingIdForPricing = null,
        CurrencyConversion? currencyConversion = null,
        bool useLiveCost = false)
    {
        var effectiveMarginPercent = mapping.MarginPercentOverride ?? defaultMarginPercent;
        var effective = SupplierEffectiveCost.Resolve(
            useLiveCost, mapping, availability, currency => currencyConversion?.NormalizeToBaseCurrency(1m, currency) is not null);
        var ownCost = availability is not null && string.Equals(availability.ExternalProductId, mapping.ExternalProductId, StringComparison.Ordinal) ? availability : null;
        var costInBaseCurrency = currencyConversion?.NormalizeToBaseCurrency(effective.Amount, effective.Currency);
        var sellingPrice = effectiveMarginPercent is decimal margin && costInBaseCurrency is decimal cost
            ? cost * (1 + margin / 100m)
            : (decimal?)null;
        return new(
            mapping.Id,
            mapping.SupplierId,
            mapping.InternalProductId,
            mapping.InternalProductVariantId,
            mapping.ExternalProductId,
            mapping.ExternalSku,
            mapping.ExternalName,
            mapping.BuyingPrice,
            mapping.Currency,
            mapping.Priority,
            mapping.Status.ToString(),
            mapping.CreatedOnUtc,
            internalProductName,
            internalVariantSku,
            availability?.AvailabilityState.ToString(),
            availability?.AvailableQuantity,
            availability?.LastCheckedAtUtc,
            mapping.MarginPercentOverride,
            effectiveMarginPercent,
            sellingPrice,
            selectedMappingIdForPricing == mapping.Id,
            ownCost?.LiveCost,
            ownCost?.LiveCostCurrency,
            ownCost?.LiveCostCheckedAtUtc,
            effective.IsLive,
            ownCost?.PendingCost,
            ownCost?.PendingCostCurrency);
    }

    public static SupplierCatalogItemDto ToCatalogItemDto(SupplierCatalogItem item) => new(
        item.ExternalProductId,
        item.Name,
        item.BrandName,
        item.Currency,
        item.MinFaceValue,
        item.MaxFaceValue,
        item.Available,
        item.ImageUrl,
        item.Description);
}

/// <summary>
/// A snapshot of exchange rates for converting a mapping's <c>BuyingPrice</c> (in the supplier's own
/// currency, e.g. INR) into the platform base currency (e.g. USD) for admin display — the same
/// amount-divided-by-rate convention <c>SupplierRoutingEngine.NormalizeToBaseCurrency</c> uses for
/// checkout-time cost comparison, applied here so the mapping list's "Selling Price" isn't shown as if
/// it were still in the supplier's currency.
/// </summary>
/// <param name="Rates">Units of that currency per one <see cref="BaseCurrency"/> unit.</param>
public sealed record CurrencyConversion(string BaseCurrency, IReadOnlyDictionary<string, decimal> Rates)
{
    public decimal? NormalizeToBaseCurrency(decimal amount, string currency)
    {
        if (string.Equals(currency, BaseCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return amount;
        }

        return Rates.TryGetValue(currency, out var rate) && rate > 0
            ? amount / rate
            : null;
    }
}
