using HAMBOX.Application.Abstractions;
using HAMBOX.Modules.Suppliers.Application.Abstractions;

namespace HAMBOX.Modules.Suppliers.Application.Services;

/// <summary>
/// The rates checkout compares supplier costs with (admin override, else live, else static fallback), for the places in this
/// module that need the same answer: the links list, the price check during the sync, and the supplier price search.
/// </summary>
internal sealed class SupplierCurrencyRates(IPlatformSettingsProvider platformSettings, ICurrencyExchangeRateProvider exchangeRateProvider)
    : ISupplierCurrencyRates
{
    public async Task<CurrencyConversion> GetAsync(CancellationToken cancellationToken = default)
    {
        var settings = await platformSettings.GetCurrencyAsync(cancellationToken);
        var fetched = await exchangeRateProvider.GetRatesAsync(cancellationToken);
        var rates = ExchangeRatePrecedence.Resolve(settings.SupportedCurrencies, fetched, settings.StaticRates);
        rates.TryAdd(settings.BaseCurrency, 1m);
        return new CurrencyConversion(settings.BaseCurrency, rates);
    }
}
