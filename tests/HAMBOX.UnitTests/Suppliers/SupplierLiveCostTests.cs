using HAMBOX.Infrastructure.Currency;
using HAMBOX.Modules.Commerce.Application.Abstractions;
using HAMBOX.Modules.Commerce.Infrastructure.Services;
using HAMBOX.Modules.Suppliers.Application.Abstractions;
using HAMBOX.Modules.Suppliers.Application.Contracts;
using HAMBOX.Modules.Suppliers.Application.Features.Suppliers;
using HAMBOX.Modules.Suppliers.Application.Options;
using HAMBOX.Modules.Suppliers.Application.Services;
using HAMBOX.Modules.Suppliers.Domain.Suppliers;
using HAMBOX.Modules.Suppliers.Infrastructure.Persistence;
using HAMBOX.Modules.Suppliers.Infrastructure.Services;
using HAMBOX.UnitTests.Catalog.Inventory.VariantLifecycle;
using HAMBOX.UnitTests.Commerce.TestDoubles;
using HAMBOX.UnitTests.Suppliers.TestDoubles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ProviderState = HAMBOX.Modules.Suppliers.Application.Abstractions.SupplierAvailabilityState;

namespace HAMBOX.UnitTests.Suppliers;

/// <summary>
/// The price a supplier reports on its own ("live cost"): how it is stored, when a jump is held for a person to look at,
/// and that it can only ever change what we compare and charge, never what we send the supplier when buying.
/// </summary>
public sealed class SupplierLiveCostTests
{
    private sealed class RecordingAlerts : ISupplierCostAlerts
    {
        public List<SupplierCostAlert> Raised { get; } = [];
        public bool Throws { get; set; }

        public Task RaiseAsync(IReadOnlyList<SupplierCostAlert> alerts, CancellationToken cancellationToken = default)
        {
            Raised.AddRange(alerts);
            return Throws ? throw new InvalidOperationException("alerts are down") : Task.CompletedTask;
        }
    }

    private sealed class Harness
    {
        public required SuppliersDbContext Db { get; init; }
        public required FakeSupplierProvider Provider { get; init; }
        public required SupplierAvailabilityService Sync { get; init; }
        public required RecordingAlerts Alerts { get; init; }
        public required Supplier Supplier { get; init; }
        public required SupplierProductMapping Mapping { get; init; }

        public async Task ReportAsync(decimal? cost, string? currency = "USD", ProviderState state = ProviderState.Available, string id = "EXT-1")
        {
            Provider.AvailabilityResponse = new SupplierAvailabilityResult(
                true, [new SupplierAvailabilityItem(id, state, null, DateTimeOffset.UtcNow, cost, currency)], null);
            Assert.True((await Sync.SyncSupplierAsync(Supplier.Id)).IsSuccess);
            Db.ChangeTracker.Clear();
        }

        public Task<SupplierProductAvailability> RowAsync() => Db.SupplierProductAvailabilities.AsNoTracking().SingleAsync();

        public Task<List<string?>> AuditsAsync(SupplierAuditAction action) =>
            Db.SupplierAuditLogs.AsNoTracking().Where(l => l.Action == action).Select(l => l.DetailsJson).ToListAsync();

        public async Task<SupplierRoutingCandidate> RouteAsync()
        {
            var rates = new CurrencyExchangeRateService(
                new FakeCurrencyExchangeRateProvider(), new MemoryCache(new MemoryCacheOptions()), Options.Create(new CurrencySettings()),
                TimeProvider.System, new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
            var engine = new SupplierRoutingEngine(Db, new SupplierProviderRegistry([Provider]), rates, Options.Create(new SupplierAvailabilityOptions()));
            return Assert.Single((await engine.ResolveAsync(new SupplierRoutingRequest(Mapping.InternalProductId, Guid.NewGuid(), 1))).EligibleByCostAscending);
        }
    }

    private static async Task<Harness> CreateAsync(decimal buyingPrice = 10m, string currency = "USD", bool useLiveCost = true)
    {
        var db = SuppliersTestDbContextFactory.Create();
        var supplier = Supplier.Create("Bamboo", "BAMBOO", "Fake", SupplierAuthenticationType.None, null, 0);
        supplier.SetUseLiveCost(useLiveCost);
        var mapping = SupplierProductMapping.Create(supplier.Id, Guid.NewGuid(), "EXT-1", null, "Steam 10", buyingPrice, currency, 0);
        db.AddRange(supplier, mapping);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var provider = new FakeSupplierProvider("Fake");
        var alerts = new RecordingAlerts();
        var sync = new SupplierAvailabilityService(
            db, new SupplierProviderRegistry([provider]), new SupplierCurrencyRates(new FakeCommerceSettingsProvider(), new FakeCurrencyExchangeRateProvider()),
            alerts, Options.Create(new SupplierAvailabilityOptions()), NullLogger<SupplierAvailabilityService>.Instance);
        return new Harness { Db = db, Provider = provider, Sync = sync, Alerts = alerts, Supplier = supplier, Mapping = mapping };
    }

    [Fact]
    public async Task A_small_change_is_stored_and_audited_once_without_touching_the_typed_price()
    {
        var h = await CreateAsync();
        await h.ReportAsync(9.3m);
        await h.ReportAsync(9.3m);

        var row = await h.RowAsync();
        Assert.Equal((9.3m, "USD"), (row.LiveCost, row.LiveCostCurrency));
        Assert.NotNull(row.LiveCostCheckedAtUtc);
        Assert.Null(row.PendingCost);
        Assert.Equal(10m, (await h.Db.SupplierProductMappings.AsNoTracking().SingleAsync()).BuyingPrice);
        Assert.Contains("9.3", Assert.Single(await h.AuditsAsync(SupplierAuditAction.LiveCostChanged)));
        Assert.Empty(h.Alerts.Raised);
    }

    [Fact]
    public async Task A_sharp_rise_applies_at_once_and_raises_one_alert()
    {
        var h = await CreateAsync();
        await h.ReportAsync(13m);
        await h.ReportAsync(13m);

        Assert.Equal(13m, (await h.RowAsync()).LiveCost);
        var alert = Assert.Single(h.Alerts.Raised);
        Assert.Equal((false, 10m, 13m, 30m), (alert.Held, alert.OldCost, alert.NewCost, alert.ChangePercent));
        Assert.Equal((h.Mapping.Id, "Bamboo", true), (alert.MappingId, alert.SupplierName, alert.InUse));
    }

    [Fact]
    public async Task A_sharp_drop_is_held_until_accepted_and_alerts_once()
    {
        var h = await CreateAsync();
        await h.ReportAsync(9m);
        await h.ReportAsync(1m);
        await h.ReportAsync(1m);

        var row = await h.RowAsync();
        Assert.Equal((9m, 1m, "USD"), (row.LiveCost, row.PendingCost, row.PendingCostCurrency));
        Assert.Equal(9m, (await h.RouteAsync()).CostInBaseCurrency);
        Assert.True(Assert.Single(h.Alerts.Raised).Held);

        var accept = new AcceptPendingSupplierCostCommandHandler(h.Db, new FakeCurrentUserService("admin-1"));
        Assert.True((await accept.Handle(new AcceptPendingSupplierCostCommand(h.Supplier.Id, h.Mapping.Id, 2m, "USD"), default)).IsFailure);
        Assert.True((await accept.Handle(new AcceptPendingSupplierCostCommand(h.Supplier.Id, h.Mapping.Id, 1m, "USD"), default)).IsSuccess);
        h.Db.ChangeTracker.Clear();

        row = await h.RowAsync();
        Assert.Equal((1m, (decimal?)null), (row.LiveCost, row.PendingCost));
        Assert.Equal(1m, (await h.RouteAsync()).CostInBaseCurrency);
        Assert.Single(await h.AuditsAsync(SupplierAuditAction.LiveCostAccepted));
        await h.ReportAsync(1m);
        Assert.Null((await h.RowAsync()).PendingCost);
    }

    [Fact]
    public async Task A_held_drop_clears_itself_when_the_supplier_goes_back_to_normal()
    {
        var h = await CreateAsync();
        await h.ReportAsync(1m);
        await h.ReportAsync(9.5m);

        var row = await h.RowAsync();
        Assert.Equal((9.5m, (decimal?)null), (row.LiveCost, row.PendingCost));
    }

    [Fact]
    public async Task The_change_is_measured_across_currencies()
    {
        // The fake provider answers with no live rates, so the seeded 0.92 EUR per USD applies: 9.2 EUR is exactly 10 USD.
        var h = await CreateAsync(buyingPrice: 10m, currency: "USD");
        await h.ReportAsync(9.2m, "EUR");

        Assert.Equal((9.2m, "EUR"), ((await h.RowAsync()).LiveCost, (await h.RowAsync()).LiveCostCurrency));
        Assert.Empty(h.Alerts.Raised);
        Assert.Equal(10m, Math.Round((await h.RouteAsync()).CostInBaseCurrency, 2));
    }

    [Theory]
    [InlineData(0, "USD")]
    [InlineData(-1, "USD")]
    [InlineData(9, "XXX")]
    [InlineData(9, null)]
    public async Task A_cost_we_cannot_use_is_ignored_and_the_typed_price_stays(int cost, string? currency)
    {
        var h = await CreateAsync();
        await h.ReportAsync(cost, currency);

        Assert.Null((await h.RowAsync()).LiveCost);
        Assert.Equal(10m, (await h.RouteAsync()).CostInBaseCurrency);
    }

    [Fact]
    public async Task When_the_supplier_stops_reporting_a_price_we_go_back_to_the_typed_one()
    {
        var h = await CreateAsync();
        await h.ReportAsync(9m);
        await h.ReportAsync(null, null, ProviderState.Unavailable);
        Assert.Equal(9m, (await h.RowAsync()).LiveCost);
        await h.ReportAsync(null, null);
        Assert.Null((await h.RowAsync()).LiveCost);
        Assert.Equal(10m, (await h.RouteAsync()).CostInBaseCurrency);
    }

    [Fact]
    public async Task Nothing_changes_while_the_switch_is_off()
    {
        var h = await CreateAsync(useLiveCost: false);
        await h.ReportAsync(9.3m);

        Assert.Equal(9.3m, (await h.RowAsync()).LiveCost);
        var candidate = await h.RouteAsync();
        Assert.Equal((10m, 10m, "USD"), (candidate.CostInBaseCurrency, candidate.OriginalCost, candidate.OriginalCurrency));
        Assert.False(new Supplier[] { Supplier.Create("n", "c", "p", SupplierAuthenticationType.None, null, 0) }[0].UseLiveCost);
    }

    [Fact]
    public async Task A_link_pointed_at_another_supplier_product_never_uses_the_old_products_cost()
    {
        var h = await CreateAsync();
        await h.ReportAsync(9.3m);
        var mapping = await h.Db.SupplierProductMappings.SingleAsync();
        mapping.Update("EXT-2", null, null, 50m, "USD", 0, SupplierMappingStatus.Active, null);
        await h.Db.SaveChangesAsync();
        h.Db.ChangeTracker.Clear();

        Assert.Equal(50m, (await h.RouteAsync()).CostInBaseCurrency);
        await h.ReportAsync(49m, id: "EXT-2");
        Assert.Equal(49m, (await h.RowAsync()).LiveCost);
        Assert.Empty(h.Alerts.Raised);
    }

    [Fact]
    public async Task A_link_with_no_typed_price_stays_unusable_because_that_number_is_sent_when_buying()
    {
        var h = await CreateAsync(buyingPrice: 0m);
        await h.ReportAsync(9.3m);
        await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(h.RouteAsync);
    }

    [Fact]
    public async Task Buying_still_sends_the_typed_price_as_the_card_value()
    {
        var h = await CreateAsync();
        await h.ReportAsync(9.3m);
        Assert.Equal(9.3m, (await h.RouteAsync()).CostInBaseCurrency);

        SupplierPurchaseRequest? sent = null;
        h.Provider.PurchaseResponder = (request, _) => { sent = request; return new SupplierPurchaseResult(true, "P", ["CODE"], null, null); };
        var buying = new SupplierFulfillmentService(h.Db, new SupplierProviderRegistry([h.Provider]), NullLogger<SupplierFulfillmentService>.Instance);
        var created = await buying.RequestFulfillmentAsync(new SupplierFulfillmentRequest(Guid.NewGuid(), Guid.NewGuid(), h.Supplier.Id, h.Mapping.Id, 1));
        await buying.ProcessAsync(created.Value.FulfillmentId);

        Assert.Equal((10m, "USD"), (sent!.UnitFaceValue, sent.Currency));
    }

    [Fact]
    public async Task A_failing_alert_channel_never_loses_the_sync()
    {
        var h = await CreateAsync();
        h.Alerts.Throws = true;
        await h.ReportAsync(13m);
        Assert.Equal(13m, (await h.RowAsync()).LiveCost);
    }

    [Theory]
    [InlineData(true, 9.3)]
    [InlineData(false, 10)]
    public async Task The_links_list_shows_the_same_cost_the_store_uses(bool on, double cost)
    {
        var h = await CreateAsync(useLiveCost: on);
        await h.ReportAsync(9.3m);
        var handler = new GetSupplierMappingsQueryHandler(h.Db, TestCatalogDbContextFactory.Create(), new FakeCommerceSettingsProvider(), new FakeCurrencyExchangeRateProvider());

        var dto = Assert.Single((await handler.Handle(new GetSupplierMappingsQuery(h.Supplier.Id), default)).Value);

        Assert.Equal((10m, 9.3m, "USD", on), (dto.BuyingPrice, dto.LiveCost, dto.LiveCostCurrency, dto.UsesLiveCost));
        Assert.Equal((decimal)cost * (1 + dto.EffectiveMarginPercent!.Value / 100m), dto.SellingPrice);
    }

    [Fact]
    public async Task The_switch_is_audited()
    {
        var h = await CreateAsync(useLiveCost: false);
        var handler = new SetSupplierUseLiveCostCommandHandler(h.Db, new FakeCurrentUserService("admin-1"));
        Assert.True((await handler.Handle(new SetSupplierUseLiveCostCommand(h.Supplier.Id, true), default)).IsSuccess);
        Assert.True((await h.Db.Suppliers.AsNoTracking().SingleAsync()).UseLiveCost);
        Assert.Single(await h.AuditsAsync(SupplierAuditAction.LiveCostUseChanged));
        Assert.True((await handler.Handle(new SetSupplierUseLiveCostCommand(Guid.NewGuid(), true), default)).IsFailure);
    }
}
