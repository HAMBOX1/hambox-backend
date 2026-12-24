using HAMBOX.Modules.Catalog.Application.Features.Products.Storefront;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.IntegrationTests.Catalog;

/// <summary>
/// Most products have no price of their own (0): their variants do. Sorting and the price range go by what the card says,
/// a sale that is running included.
/// </summary>
public sealed class StorefrontPriceTests(CatalogImportHarness harness) : IClassFixture<CatalogImportHarness>
{
    private async Task<Guid> SeedAsync()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var db = harness.NewContext();
        var category = Category.Create("ف", $"Price {tag}", $"price-{tag}");
        db.Add(category);

        Product Sell(string name, decimal own, params decimal[] prices)
        {
            var product = Product.Create(name, name, "d", "d", own, category.Id);
            product.Activate();
            db.Add(product);
            foreach (var price in prices)
            {
                var variant = ProductVariant.Create(product.Id, $"{name}-{price:0}-{tag}", priceOverride: price);
                variant.Activate();
                db.Add(variant);
            }

            return product;
        }

        ProductVariant Only(Product product) => db.ChangeTracker.Entries<ProductVariant>().Select(e => e.Entity).Single(v => v.ProductId == product.Id);

        var now = DateTimeOffset.UtcNow;
        Only(Sell("OnSale", 0, 99)).SetSale(89, now.AddDays(-1), now.AddDays(1));
        Only(Sell("SaleLater", 0, 95)).SetSale(10, now.AddDays(5), null);
        Sell("Several", 0, 200, 20);
        Sell("Priced", 50, 50);
        Sell("Plain", 5);

        // What nobody can buy says nothing about the price.
        var several = db.ChangeTracker.Entries<Product>().Single(e => e.Entity.NameEn == "Several").Entity;
        db.Add(ProductVariant.Create(several.Id, $"draft-{tag}", priceOverride: 1));
        await db.SaveChangesAsync();
        return category.Id;
    }

    [Fact]
    public async Task ProductsAreSorted_ByThePriceTheyStartFrom()
    {
        var category = await SeedAsync();
        await using var db = harness.NewContext();
        var products = db.Products.Where(p => p.CategoryId == category);

        Assert.Equal(["Plain", "Several", "Priced", "OnSale", "SaleLater"], await ProductOffers.ByPrice(db, products, descending: false).Select(p => p.NameEn).ToListAsync());
        Assert.Equal(["SaleLater", "OnSale", "Priced", "Several", "Plain"], await ProductOffers.ByPrice(db, products, descending: true).Select(p => p.NameEn).ToListAsync());
    }

    [Fact]
    public async Task ThePriceRange_KnowsARunningSale()
    {
        var category = await SeedAsync();
        await using var db = harness.NewContext();
        async Task<string[]> FoundAsync(decimal? min, decimal? max) =>
            await (await StorefrontFilterContext.CreateAsync(db, new(CategoryIds: [category], MinPrice: min, MaxPrice: max), null, default))
                .Products().OrderBy(p => p.NameEn).Select(p => p.NameEn).ToArrayAsync();

        Assert.Equal(["OnSale"], await FoundAsync(85, 90));
        Assert.Equal(["SaleLater"], await FoundAsync(91, 100));

        var panel = await StorefrontFilterPanel.BuildAsync(db, await StorefrontFilterContext.CreateAsync(db, new(CategoryIds: [category], MinPrice: null, MaxPrice: null), null, default), default);
        Assert.Equal((5m, 200m), (panel.MinPrice, panel.MaxPrice));
    }
}
