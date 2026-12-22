namespace HAMBOX.Modules.Catalog.Application.Abstractions;

/// <summary>The rates the store converts with: units of each currency per one US dollar.</summary>
public interface ICatalogExchangeRates
{
    Task<IReadOnlyDictionary<string, decimal>> GetAsync(CancellationToken cancellationToken);
}
