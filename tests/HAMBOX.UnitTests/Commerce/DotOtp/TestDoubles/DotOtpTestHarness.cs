using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Catalog.Infrastructure.Persistence;
using HAMBOX.Modules.Commerce.Application.Features.Checkout.DotOtp;
using HAMBOX.Modules.Commerce.Application.Memberships;
using HAMBOX.Modules.Commerce.Application.Options;
using HAMBOX.Modules.Commerce.Application.Referrals;
using HAMBOX.Modules.Commerce.Application.Services;
using HAMBOX.Modules.Commerce.Application.Services.DotOtp;
using HAMBOX.Modules.Commerce.Domain.Carts;
using HAMBOX.Modules.Commerce.Infrastructure.Persistence;
using HAMBOX.UnitTests.Commerce.Dot.TestDoubles;
using HAMBOX.UnitTests.Commerce.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;


namespace HAMBOX.UnitTests.Commerce.DotOtp.TestDoubles;

/// <summary>Wires the DOT OTP handlers/services against in-memory contexts and fakes (sibling of <c>DotFawryTestHarness</c>).</summary>
internal sealed class DotOtpTestHarness
{
    public required CommerceDbContext CommerceDb { get; init; }
    public required CatalogDbContext CatalogDb { get; init; }
    public required FakeCurrentUserService CurrentUser { get; init; }
    public required FakeInventoryEngine InventoryEngine { get; init; }
    public required FakeDotOtpPaymentGateway Gateway { get; init; }
    public required FakePaymentGatewayConfigurationProvider GatewaySettings { get; init; }
    public required FakeCommunicationService Communication { get; init; }
    public required FakeOperationalJobQueue JobQueue { get; init; }
    public required ManualTimeProvider Clock { get; init; }
    public required InitiateDotOtpCheckoutCommandHandler InitiateHandler { get; init; }
    public required DotOtpPaymentService PaymentService { get; init; }

    public static DotOtpTestHarness Create(string? userId = "user-1")
    {
        var (commerceDb, catalogDb) = CommerceTestDbContextFactory.Create();
        var currentUser = new FakeCurrentUserService(userId);
        var inventoryEngine = new FakeInventoryEngine(catalogDb);
        var gateway = new FakeDotOtpPaymentGateway();
        var communication = new FakeCommunicationService();
        var jobQueue = new FakeOperationalJobQueue();
        var platformSettings = new FakeDotPlatformSettingsProvider();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero));
        var gatewaySettings = new FakePaymentGatewayConfigurationProvider
        {
            DotOtp = new DotOtpSettings
            {
                BaseUrl = "https://dot-jo.biz",
                PartnerId = "partner_test",
                ServiceId = "svc-default",
                Username = "test-user",
                Password = "test-pass",
                IsTestMode = true,
                AdditionalConfigJson = DotOtpConfigDefaults.JordanSeedJson,
            },
        };

        var cartResponseBuilder = new CartResponseBuilder(
            commerceDb, catalogDb, new FakePromotionEngine(), new FakeMembershipEngine(), currentUser, gatewaySettings);
        var fulfillmentRouter = new FakeFulfillmentRouter();
        var cartLineValidator = new CartLineValidator(inventoryEngine, fulfillmentRouter, new NullSupplierPricingEngine());

        var fulfillmentService = new OrderFulfillmentService(
            commerceDb, inventoryEngine, new NullSupplierFulfillmentService(), fulfillmentRouter,
            new NullSupplierPricingEngine(), HAMBOX.UnitTests.Suppliers.TestDoubles.SuppliersTestDbContextFactory.Create(),
            new FakeDeliveryTicketService(), NullLogger<OrderFulfillmentService>.Instance);
        var referralLifecycle = new ReferralLifecycleService(
            commerceDb, platformSettings, new ReferralRewardService(commerceDb, new FakeMembershipEngine()),
            new HAMBOX.Modules.Commerce.Application.Points.PurchasePointsService(
                commerceDb, platformSettings, NullLogger<HAMBOX.Modules.Commerce.Application.Points.PurchasePointsService>.Instance),
            communication, NullLogger<ReferralLifecycleService>.Instance);

        var paymentService = new DotOtpPaymentService(
            commerceDb,
            catalogDb,
            new FakeCommerceTransactionService(),
            gateway,
            gatewaySettings,
            new PromotionRedemptionService(commerceDb),
            referralLifecycle,
            communication,
            jobQueue,
            NullLogger<DotOtpPaymentService>.Instance,
            clock);

        var initiateHandler = new InitiateDotOtpCheckoutCommandHandler(
            commerceDb,
            catalogDb,
            LegalTestDbContextFactory.Create(),
            currentUser,
            inventoryEngine,
            cartResponseBuilder,
            cartLineValidator,
            new FakeMembershipAccessProvider(),
            gateway,
            gatewaySettings,
            platformSettings,
            new FakePhoneBlocklist(),
            NullLogger<InitiateDotOtpCheckoutCommandHandler>.Instance,
            clock);

        return new DotOtpTestHarness
        {
            CommerceDb = commerceDb,
            CatalogDb = catalogDb,
            CurrentUser = currentUser,
            InventoryEngine = inventoryEngine,
            Gateway = gateway,
            GatewaySettings = gatewaySettings,
            Communication = communication,
            JobQueue = jobQueue,
            Clock = clock,
            InitiateHandler = initiateHandler,
            PaymentService = paymentService,
        };
    }

    public static InitiateDotOtpCheckoutCommand Command(
        string wallet = "zaincash-jo", string phone = "0791234567", string country = "JO", string language = "en") =>
        new("buyer@example.com", country, phone, "Buyer Name", wallet, "127.0.0.1", "test-agent", language);

    public void UseConfig(string json) =>
        GatewaySettings.DotOtp = new DotOtpSettings
        {
            BaseUrl = GatewaySettings.DotOtp.BaseUrl,
            PartnerId = GatewaySettings.DotOtp.PartnerId,
            ServiceId = GatewaySettings.DotOtp.ServiceId,
            Username = GatewaySettings.DotOtp.Username,
            Password = GatewaySettings.DotOtp.Password,
            IsTestMode = true,
            AdditionalConfigJson = json,
        };

    public async Task<(Product Product, ProductVariant Variant)> SeedCartWithProductAsync(decimal price = 10m, int stock = 5)
    {
        var category = Category.Create("فئة", "Category", $"category-{Guid.NewGuid():N}");
        var product = Product.Create("منتج", "Product", "وصف", "Description", price, category.Id);
        product.Activate();
        var variant = ProductVariant.Create(product.Id, $"SKU-{Guid.NewGuid():N}");
        variant.Activate();
        CatalogDb.Categories.Add(category);
        CatalogDb.Products.Add(product);
        CatalogDb.ProductVariants.Add(variant);
        await CatalogDb.SaveChangesAsync(CancellationToken.None);
        InventoryEngine.AvailableStockByVariant[variant.Id] = stock;

        var cart = ShoppingCart.CreateForUser(CurrentUser.UserId!);
        cart.AddOrUpdateItem(product.Id, 1, product.Price, variant.Id);
        CommerceDb.ShoppingCarts.Add(cart);
        await CommerceDb.SaveChangesAsync(CancellationToken.None);
        return (product, variant);
    }
}
