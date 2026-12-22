using HAMBOX.Infrastructure.Currency;
using HAMBOX.Modules.Catalog.Application.Abstractions;

namespace HAMBOX.Modules.Catalog.Infrastructure.Services;

internal sealed class CatalogExchangeRates(CurrencyExchangeRateService service) : ICatalogExchangeRates
{
    public async Task<IReadOnlyDictionary<string, decimal>> GetAsync(CancellationToken cancellationToken) =>
        (await service.GetRatesAsync(cancellationToken)).Rates;
}
