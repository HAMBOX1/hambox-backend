using HAMBOX.Modules.Suppliers.Application.Services;

namespace HAMBOX.Modules.Suppliers.Application.Abstractions;

public interface ISupplierCurrencyRates
{
    Task<CurrencyConversion> GetAsync(CancellationToken cancellationToken = default);
}

/// <summary>One sharp move in the price a supplier reports. <paramref name="Held"/> means it waits for a person to accept it.</summary>
/// <param name="OldCost">In <paramref name="OldCurrency"/>: the last reported price, or the typed buying price the first time.</param>
/// <param name="InUse">Whether this supplier's reported prices drive the store right now.</param>
public sealed record SupplierCostAlert(
    Guid SupplierId, string SupplierName, Guid MappingId, string ProductLabel,
    decimal OldCost, string OldCurrency, decimal NewCost, string NewCurrency, decimal ChangePercent, bool Held, bool InUse);

/// <summary>Tells the admins about sharp price moves. Implemented in Commerce, which owns the dashboard alerts.</summary>
public interface ISupplierCostAlerts
{
    Task RaiseAsync(IReadOnlyList<SupplierCostAlert> alerts, CancellationToken cancellationToken = default);
}
