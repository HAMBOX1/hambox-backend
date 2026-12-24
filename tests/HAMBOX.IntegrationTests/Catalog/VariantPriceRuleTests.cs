using HAMBOX.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Errors;
using HAMBOX.Modules.Catalog.Application.Features.Inventory;
using HAMBOX.Modules.Catalog.Application.Features.Products;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.IntegrationTests.Catalog;

/// <summary>A variant that would sell for nothing can't be put on sale, whichever button is used.</summary>
public sealed class VariantPriceRuleTests(CatalogImportHarness harness) : IClassFixture<CatalogImportHarness>
{
    private async Task<(Guid Product, Guid Priced, Guid Free, Guid FromSupplier)> SeedAsync()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var db = harness.NewContext();
        var category = Category.Create("فئة", $"Rule {tag}", $"rule-{tag}");
        var product = Product.Create("لعبة", $"Rule {tag}", "وصف", "Description", 0m, category.Id);
        ProductVariant priced = ProductVariant.Create(product.Id, $"PRI-{tag}", priceOverride: 5m), free = ProductVariant.Create(product.Id, $"FRE-{tag}"),
            supplier = ProductVariant.Create(product.Id, $"SUP-{tag}");
        supplier.SetFulfillmentMode(FulfillmentMode.SupplierOnly);
        db.AddRange(category, product, priced, free, supplier);
        await db.SaveChangesAsync();
        return (product.Id, priced.Id, free.Id, supplier.Id);
    }

    private async Task<string> StatusesAsync((Guid Product, Guid Priced, Guid Free, Guid FromSupplier) seed)
    {
        await using var db = harness.NewContext();
        var all = await db.ProductVariants.Where(v => v.ProductId == seed.Product).ToDictionaryAsync(v => v.Id, v => v.Status);
        return $"{all[seed.Priced]},{all[seed.Free]},{all[seed.FromSupplier]}";
    }

    private sealed class Nobody : ICurrentUserService
    {
        public string? UserId => null;
        public string? DisplayName => null;
        public string? Email => null;
        public bool IsAuthenticated => false;
        public bool IsAdminContext => false;
        public Guid? SessionId => null;
    }

    [Fact]
    public async Task PublishingAProduct_LeavesAVariantWithoutAPriceAsADraft()
    {
        var seed = await SeedAsync();
        await using var db = harness.NewContext();
        Assert.True((await new PublishProductCommandHandler(db).Handle(new PublishProductCommand(seed.Product), CancellationToken.None)).IsSuccess);
        Assert.Equal("Active,Draft,Active", await StatusesAsync(seed));
    }

    [Fact]
    public async Task PublishingAProduct_IsRefused_WhenAVariantIsSwitchedOnWithoutAPrice()
    {
        var seed = await SeedAsync();
        await using var db = harness.NewContext();
        (await db.ProductVariants.SingleAsync(v => v.Id == seed.Free)).Activate();
        await db.SaveChangesAsync();
        var result = await new PublishProductCommandHandler(db).Handle(new PublishProductCommand(seed.Product), CancellationToken.None);
        Assert.Equal(CatalogErrors.ProductNotPublishableFreeVariant("x").Code, result.IsFailure ? result.Error.Code : "published");
    }

    [Fact]
    public async Task ActivatingAllVariants_SkipsTheOneWithoutAPrice()
    {
        var seed = await SeedAsync();
        await using var db = harness.NewContext();
        Assert.Equal(2, (await new ActivateProductVariantsCommandHandler(db, new Nobody()).Handle(new ActivateProductVariantsCommand(seed.Product), CancellationToken.None)).Value);
        Assert.Equal("Active,Draft,Active", await StatusesAsync(seed));
    }

    [Fact]
    public async Task ActivatingOneVariantWithoutAPrice_IsRefused()
    {
        var seed = await SeedAsync();
        await using var db = harness.NewContext();
        var result = await new ActivateProductVariantCommandHandler(db, new Nobody()).Handle(new ActivateProductVariantCommand(seed.Free), CancellationToken.None);
        Assert.Equal(CatalogErrors.VariantNeedsPrice, result.Error);
        Assert.Equal("Draft,Draft,Draft", await StatusesAsync(seed));
    }

    [Fact]
    public async Task ActivatingChosenVariants_IsRefused_WhenOneHasNoPrice()
    {
        var seed = await SeedAsync();
        await using var db = harness.NewContext();
        var handler = new BulkUpdateProductVariantsCommandHandler(db, new Nobody());
        Assert.Equal(CatalogErrors.VariantNeedsPrice, (await handler.Handle(
            new BulkUpdateProductVariantsCommand(seed.Product, [seed.Priced, seed.Free], null, ProductVariantStatus.Active), CancellationToken.None)).Error);
        Assert.Equal("Draft,Draft,Draft", await StatusesAsync(seed));
        Assert.Equal(2, (await handler.Handle(
            new BulkUpdateProductVariantsCommand(seed.Product, [seed.Priced, seed.Free], 4m, ProductVariantStatus.Active), CancellationToken.None)).Value);
        Assert.Equal("Active,Active,Draft", await StatusesAsync(seed));
    }

    private sealed class Everything : ICurrentUserPermissions
    {
        public bool Has(string permission) => true;
    }

    private async Task<string> SaveAsync(Guid variantId, decimal? price, ProductVariantStatus status, int sortOrder = 0)
    {
        await using var db = harness.NewContext();
        var sku = (await db.ProductVariants.AsNoTracking().SingleAsync(v => v.Id == variantId)).Sku;
        var result = await new UpdateProductVariantCommandHandler(db, new Nobody(), new Everything()).Handle(
            new UpdateProductVariantCommand(variantId, sku, null, price, null, sortOrder, status, true, null, 5, []), CancellationToken.None);
        return result.IsSuccess ? "saved" : result.Error.Code;
    }

    [Fact]
    public async Task SavingAVariantFromItsOwnForm_CannotLeaveItOnSaleForNothing()
    {
        var seed = await SeedAsync();

        Assert.Equal(CatalogErrors.VariantNeedsPrice.Code, await SaveAsync(seed.Free, null, ProductVariantStatus.Active));
        Assert.Equal("saved", await SaveAsync(seed.Priced, 5m, ProductVariantStatus.Active));
        Assert.Equal(CatalogErrors.VariantNeedsPrice.Code, await SaveAsync(seed.Priced, null, ProductVariantStatus.Active));
        Assert.Equal("Active,Draft,Draft", await StatusesAsync(seed));
        await using (var db = harness.NewContext())
        {
            Assert.Equal(5m, (await db.ProductVariants.SingleAsync(v => v.Id == seed.Priced)).PriceOverride);
        }

        // Taking it off sale may clear the price, and a supplier's variant gets its price from the supplier.
        Assert.Equal("saved", await SaveAsync(seed.Priced, null, ProductVariantStatus.Inactive));
        Assert.Equal("saved", await SaveAsync(seed.FromSupplier, null, ProductVariantStatus.Active));
    }

    [Fact]
    public async Task AVariantThatWasAlreadyOnSaleForNothing_CanStillBeEdited()
    {
        var seed = await SeedAsync();
        await using (var db = harness.NewContext())
        {
            (await db.ProductVariants.SingleAsync(v => v.Id == seed.Free)).Activate();
            await db.SaveChangesAsync();
        }

        Assert.Equal("saved", await SaveAsync(seed.Free, null, ProductVariantStatus.Active, sortOrder: 7));
    }
}
