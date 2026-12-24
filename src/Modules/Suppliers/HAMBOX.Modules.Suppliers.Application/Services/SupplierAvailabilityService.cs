using System.Text.Json;
using HAMBOX.Modules.Suppliers.Application.Abstractions;
using HAMBOX.Modules.Suppliers.Application.Options;
using HAMBOX.Modules.Suppliers.Domain.Suppliers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using DomainAvailabilityState = HAMBOX.Modules.Suppliers.Domain.Suppliers.SupplierAvailabilityState;
using ProviderAvailabilityState = HAMBOX.Modules.Suppliers.Application.Abstractions.SupplierAvailabilityState;

namespace HAMBOX.Modules.Suppliers.Application.Services;

/// <summary>
/// See <see cref="ISupplierAvailabilityService"/> for the contract. Nothing here branches on
/// <c>Supplier.ProviderType</c> — the provider is always resolved generically via
/// <see cref="ISupplierProviderRegistry"/>, exactly like <c>SupplierFulfillmentService</c>.
/// </summary>
internal sealed class SupplierAvailabilityService(
    ISuppliersDbContext db,
    ISupplierProviderRegistry providerRegistry,
    ISupplierCurrencyRates currencyRates,
    ISupplierCostAlerts costAlerts,
    IOptions<SupplierAvailabilityOptions> options,
    ILogger<SupplierAvailabilityService> logger) : ISupplierAvailabilityService
{
    public async Task<IReadOnlyList<SupplierAvailabilitySyncResult>> SyncAllEnabledSuppliersAsync(CancellationToken cancellationToken = default)
    {
        var supplierIds = await db.Suppliers.AsNoTracking()
            .Where(s => s.IsEnabled)
            .Where(s => db.SupplierProductMappings.Any(m => m.SupplierId == s.Id && m.Status == SupplierMappingStatus.Active))
            .Select(s => s.Id)
            .ToListAsync(cancellationToken);

        var results = new List<SupplierAvailabilitySyncResult>(supplierIds.Count);
        foreach (var supplierId in supplierIds)
        {
            try
            {
                results.Add(await SyncSupplierAsync(supplierId, triggeredByUserId: null, cancellationToken));
            }
            catch (Exception ex)
            {
                // Defensive backstop only — SyncSupplierAsync itself already catches every expected
                // provider failure. One supplier's unexpected error must never stop the loop for the rest.
                logger.LogError(ex, "Unhandled error syncing availability for supplier {SupplierId}.", supplierId);
                results.Add(new SupplierAvailabilitySyncResult(supplierId, false, 0, 0, 0, 0, "Unexpected error — see server logs."));
            }
        }

        return results;
    }

    public async Task<SupplierAvailabilitySyncResult> SyncSupplierAsync(Guid supplierId, string? triggeredByUserId = null, CancellationToken cancellationToken = default)
    {
        var supplier = await db.Suppliers.AsNoTracking().FirstOrDefaultAsync(s => s.Id == supplierId, cancellationToken);
        if (supplier is null || !supplier.IsEnabled)
        {
            return new SupplierAvailabilitySyncResult(supplierId, true, 0, 0, 0, 0, "Supplier missing or disabled — nothing to sync.");
        }

        var mappings = await db.SupplierProductMappings.AsNoTracking()
            .Where(m => m.SupplierId == supplierId && m.Status == SupplierMappingStatus.Active)
            .ToListAsync(cancellationToken);

        if (mappings.Count == 0)
        {
            return new SupplierAvailabilitySyncResult(supplierId, true, 0, 0, 0, 0, "No active mappings — nothing to sync.");
        }

        var providerResolution = providerRegistry.Resolve(supplier.ProviderType);
        if (providerResolution.IsFailure)
        {
            return new SupplierAvailabilitySyncResult(supplierId, true, 0, 0, 0, 0, "No provider registered for this supplier's type — nothing to sync.");
        }

        var externalIds = mappings.Select(m => m.ExternalProductId).Distinct(StringComparer.Ordinal).ToList();
        var context = BuildContext(supplier);
        var provider = providerResolution.Value;

        SupplierAvailabilityResult providerResult;
        try
        {
            providerResult = await provider.GetAvailabilityAsync(new SupplierAvailabilityQuery(externalIds), context, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Availability provider call failed for supplier {SupplierId}.", supplierId);
            providerResult = new SupplierAvailabilityResult(false, [], "Provider call failed — see server logs.");
        }

        var mappingIds = mappings.Select(m => m.Id).ToList();
        var existingRows = await db.SupplierProductAvailabilities
            .Where(a => mappingIds.Contains(a.SupplierProductMappingId))
            .ToDictionaryAsync(a => a.SupplierProductMappingId, cancellationToken);

        var itemsByExternalId = providerResult.Items
            .GroupBy(i => i.ExternalProductId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        int available = 0, unavailable = 0, unknown = 0;
        var alerts = new List<SupplierCostAlert>();
        var rates = providerResult.Items.Any(i => i.UnitCost is not null) ? await currencyRates.GetAsync(cancellationToken) : null;

        foreach (var mapping in mappings)
        {
            if (!existingRows.TryGetValue(mapping.Id, out var row))
            {
                row = SupplierProductAvailability.CreateUnknown(supplierId, mapping.Id, mapping.ExternalProductId);
                db.SupplierProductAvailabilities.Add(row);
                existingRows[mapping.Id] = row;
            }

            if (providerResult.IsSuccess && itemsByExternalId.TryGetValue(mapping.ExternalProductId, out var item))
            {
                row.RecordChecked(ToDomainState(item.State), item.AvailableQuantity, item.CheckedAtUtc, mapping.ExternalProductId);
                RecordCost(supplier, mapping, row, item, rates, alerts);
            }
            else
            {
                // Either the whole provider call failed, or (defensively) this specific external id
                // wasn't in the result — either way, never overwrite the last known-good state, only
                // record that this attempt didn't produce a fresh answer.
                row.RecordSyncFailed(providerResult.Message ?? "External product id was not returned by the provider.");
            }

            switch (row.AvailabilityState)
            {
                case DomainAvailabilityState.Available: available++; break;
                case DomainAvailabilityState.Unavailable: unavailable++; break;
                default: unknown++; break;
            }
        }

        SupplierAuditWriter.Record(
            db, supplierId, SupplierAuditAction.AvailabilitySynced, actorUserId: triggeredByUserId,
            $"{{\"mappingsChecked\":{mappings.Count},\"available\":{available},\"unavailable\":{unavailable},\"unknown\":{unknown},\"providerSuccess\":{providerResult.IsSuccess.ToString().ToLowerInvariant()}}}");

        await db.SaveChangesAsync(cancellationToken);

        if (alerts.Count > 0)
        {
            try
            {
                await costAlerts.RaiseAsync(alerts, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not raise {Count} supplier price alert(s) for supplier {SupplierId}.", alerts.Count, supplierId);
            }
        }

        logger.LogInformation(
            "Supplier availability sync: supplier {SupplierId} ({SupplierCode}, {ProviderType}) — {MappingsChecked} mapping(s), " +
            "{Available} available, {Unavailable} unavailable, {Unknown} unknown, provider call succeeded={ProviderSuccess}.",
            supplierId, supplier.Code, supplier.ProviderType, mappings.Count, available, unavailable, unknown, providerResult.IsSuccess);

        return new SupplierAvailabilitySyncResult(supplierId, providerResult.IsSuccess, mappings.Count, available, unavailable, unknown, providerResult.Message);
    }

    /// <summary>Keeps what the supplier says one unit costs, next to the typed buying price and never over it.</summary>
    private void RecordCost(
        Supplier supplier, SupplierProductMapping mapping, SupplierProductAvailability row, SupplierAvailabilityItem item,
        CurrencyConversion? rates, List<SupplierCostAlert> alerts)
    {
        var cost = Math.Round(item.UnitCost ?? 0m, 4);
        var currency = item.CostCurrency?.Trim().ToUpperInvariant();
        var costInBase = cost > 0 && currency is { Length: 3 } ? rates?.NormalizeToBaseCurrency(cost, currency) : null;
        if (costInBase is null)
        {
            // Out of stock often comes without a price, so the last one is kept; on sale without a usable price means the typed one is all we have.
            if (item.State == ProviderAvailabilityState.Available)
            {
                row.ClearCost();
            }

            return;
        }

        var (oldCost, oldCurrency) = row is { LiveCost: { } live, LiveCostCurrency: { } liveCurrency }
            ? (live, liveCurrency)
            : (mapping.BuyingPrice, mapping.Currency);
        var oldInBase = oldCost > 0 ? rates!.NormalizeToBaseCurrency(oldCost, oldCurrency) : null;
        var changePercent = oldInBase is { } old ? Math.Round((costInBase.Value - old) / old * 100m, 1) : (decimal?)null;

        var change = row.RecordCost(cost, currency!, changePercent, options.Value.SharpCostChangePercent, item.CheckedAtUtc);
        if (change == SupplierCostChange.None)
        {
            return;
        }

        SupplierAuditWriter.Record(db, supplier.Id, SupplierAuditAction.LiveCostChanged, actorUserId: null, JsonSerializer.Serialize(new
        {
            mappingId = mapping.Id, externalProductId = mapping.ExternalProductId, oldCost, oldCurrency, newCost = cost, newCurrency = currency,
            changePercent, held = change == SupplierCostChange.DropHeld,
        }));

        if (change is SupplierCostChange.RoseSharply or SupplierCostChange.DropHeld)
        {
            alerts.Add(new SupplierCostAlert(
                supplier.Id, supplier.Name, mapping.Id, mapping.ExternalName ?? mapping.ExternalProductId,
                oldCost, oldCurrency, cost, currency!, changePercent!.Value, change == SupplierCostChange.DropHeld, supplier.UseLiveCost));
        }
    }

    private static DomainAvailabilityState ToDomainState(ProviderAvailabilityState state) => state switch
    {
        ProviderAvailabilityState.Available => DomainAvailabilityState.Available,
        ProviderAvailabilityState.Unavailable => DomainAvailabilityState.Unavailable,
        _ => DomainAvailabilityState.Unknown,
    };

    private static SupplierProviderContext BuildContext(Supplier supplier) => new(
        supplier.Id,
        supplier.Code,
        supplier.BaseUrl,
        new SupplierProviderCredentials(supplier.ApiKey, supplier.ApiSecret, supplier.Username, supplier.Password, supplier.BearerToken, supplier.OAuthSettingsJson),
        supplier.SettingsJson);
}
