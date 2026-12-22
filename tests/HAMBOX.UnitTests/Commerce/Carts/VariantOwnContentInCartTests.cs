using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Commerce.Application.Promotions;
using HAMBOX.Modules.Commerce.Application.Services;
using HAMBOX.Modules.Commerce.Domain.Carts;
using HAMBOX.UnitTests.Commerce.TestDoubles;

namespace HAMBOX.UnitTests.Commerce.Carts;

public sealed class VariantOwnContentInCartTests
{
    [Fact]
    public async Task ACartLine_ShowsTheVariantsOwnNameAndPicture_AndGetsItsOwnCategorysPromotions()
    {
        var (commerce, catalog) = CommerceTestDbContextFactory.Create();
        Guid main = Guid.NewGuid(), own = Guid.NewGuid();
        var product = Product.Create("منتج", "Product", "", "", 10m, main);
        ProductVariant special = ProductVariant.Create(product.Id, "SPECIAL"), plain = ProductVariant.Create(product.Id, "PLAIN");
        special.SetNames("Special", null);
        special.SetImage("/uploads/special.png");
        special.SetCategory(own);
        catalog.AddRange(product, special, plain);
        await catalog.SaveChangesAsync();
        var cart = ShoppingCart.CreateForUser("u");
        cart.AddOrUpdateItem(product.Id, 1, 10m, special.Id);
        cart.AddOrUpdateItem(product.Id, 1, 10m, plain.Id);
        var products = new Dictionary<Guid, Product> { [product.Id] = product };

        var context = await PromotionContextFactory.CreateAsync(commerce, new FakeMembershipEngine(), cart, products, false, null, null, default, catalog: catalog);
        Assert.Equal([own, main], context.Lines.Select(l => l.CategoryId!.Value));

        var dto = CommerceMapper.ToCartDto(
            cart, null, products, new Dictionary<Guid, ProductVariant> { [special.Id] = special, [plain.Id] = plain }, HAMBOX.Modules.Commerce.Application.Promotions.Models.PromotionEvaluationResult.Empty,
            imageUrls: new Dictionary<Guid, string?> { [product.Id] = "/uploads/product.png" });
        Assert.Equal([("Special", "/uploads/special.png"), ("Product", "/uploads/product.png")], dto.Items.Select(i => (i.ProductNameEn, i.ImageUrl!)));
    }
}
