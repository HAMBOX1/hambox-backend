using HAMBOX.Modules.Suppliers.Application.Abstractions;

namespace HAMBOX.UnitTests.Suppliers.TestDoubles;

internal sealed class NoSupplierCostAlerts : ISupplierCostAlerts
{
    public Task RaiseAsync(IReadOnlyList<SupplierCostAlert> alerts, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
