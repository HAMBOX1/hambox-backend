using System.Globalization;
using HAMBOX.Modules.Commerce.Application.Abstractions;
using HAMBOX.Modules.Commerce.Domain.Operations;
using HAMBOX.Modules.Commerce.Infrastructure.BackgroundJobs.Handlers;
using HAMBOX.Modules.Suppliers.Application.Abstractions;

namespace HAMBOX.Modules.Commerce.Infrastructure.Services;

/// <summary>Puts a supplier's sharp price moves on the dashboard's operational alerts, one per linked product.</summary>
internal sealed class SupplierCostAlerts(ICommerceDbContext db) : ISupplierCostAlerts
{
    public const string RoseCode = "SUPPLIER_COST_ROSE";
    public const string DropHeldCode = "SUPPLIER_COST_DROP_HELD";

    public async Task RaiseAsync(IReadOnlyList<SupplierCostAlert> alerts, CancellationToken cancellationToken = default)
    {
        foreach (var a in alerts)
        {
            var move = string.Create(CultureInfo.InvariantCulture,
                $"{a.SupplierName}: {a.ProductLabel} went from {a.OldCost:0.####} {a.OldCurrency} to {a.NewCost:0.####} {a.NewCurrency} ({a.ChangePercent:+0.#;-0.#}%).");
            var next = a.Held
                ? "The new price is on hold: open the supplier's product links to accept it."
                : a.InUse ? "It is already used to compare suppliers and to price the product." : "This supplier's reported prices are not used in the store, so check the typed buying price.";
            await OperationalAlertUpsert.UpsertAsync(
                db, a.Held ? DropHeldCode : RoseCode, a.Held ? "Supplier price dropped sharply" : "Supplier price rose sharply",
                $"{move} {next}", OperationalAlertSeverity.Warning, cancellationToken, "SupplierProductMapping", a.MappingId.ToString());
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
