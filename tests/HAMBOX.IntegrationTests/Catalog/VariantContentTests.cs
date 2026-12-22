using HAMBOX.Application.Abstractions;
using HAMBOX.Application.Membership;
using HAMBOX.Modules.Catalog.Application.Features.Categories.DeleteCategory;
using HAMBOX.Modules.Catalog.Application.Features.Categories.GetCategoryTree;
using HAMBOX.Modules.Catalog.Application.Features.Filters;
using HAMBOX.Modules.Catalog.Application.Features.Inventory;
using HAMBOX.Modules.Catalog.Application.Features.Products;
using HAMBOX.Modules.Catalog.Application.Features.Products.GetProductById;
using HAMBOX.Modules.Catalog.Application.Features.Products.GetProductFacets;
using HAMBOX.Modules.Catalog.Application.Features.Products.Storefront;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Catalog.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.IntegrationTests.Catalog;

/// <summary>What a variant says about itself is what the store, the filters and the admin see; what it doesn't say follows its product.</summary>
public sealed class VariantContentTests(CatalogImportHarness harness) : IClassFixture<CatalogImportHarness>
{
    private sealed record Seeded(string Tag, Guid Product, Guid A, Guid B, Guid Category, Guid Other, Guid Filter, string Key);

    private sealed class Everyone : IMembershipAccessProvider
    {
        public Task<MembershipAccessInfo> GetAccessInfoAsync(string? userId, CancellationToken cancellationToken = default) => Task.FromResult(MembershipAccessInfo.None);

        public Task<ProductAccessInfo> GetProductAccessAsync(string? userId, Guid productId, CancellationToken cancellationToken = default) =>
            Task.FromResult(ProductAccessInfo.Unrestricted);

        public Task<IReadOnlyDictionary<Guid, ProductAccessInfo>> GetProductsAccessAsync(string? userId, IReadOnlyCollection<Guid> productIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, ProductAccessInfo>>(productIds.ToDictionary(id => id, _ => ProductAccessInfo.Unrestricted));
    }

    private sealed class Shopper : ICurrentUserPermissions
    {
        public bool Has(string permission) => false;
    }

    private async Task<Seeded> SeedAsync()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var db = harness.NewContext();
        Category main = Category.Create("رئيسي", $"Main {tag}", $"vmain-{tag}"), other = Category.Create("أخرى", $"Other {tag}", $"vother-{tag}");
        var product = Product.Create("باقة", $"Pack {tag}", "وصف", "Pack text", 10m, main.Id);
        product.Activate();
        ProductVariant a = ProductVariant.Create(product.Id, $"A-{tag}"), b = ProductVariant.Create(product.Id, $"B-{tag}", sortOrder: 1);
        a.Activate();
        b.Activate();
        var genre = FilterDefinition.Create($"g{tag}", $"Genre {tag}", null);
        FilterValue action = FilterValue.Create(genre.Id, "action", "Action", null, 0), racing = FilterValue.Create(genre.Id, "racing", "Racing", null, 1);
        db.AddRange(main, other, product, a, b, genre, action, racing, ProductFilterValue.Create(product.Id, genre.Id, action.Id));
        await db.SaveChangesAsync();
        return new(tag, product.Id, a.Id, b.Id, main.Id, other.Id, genre.Id, genre.Key);
    }

    private async Task SaveAsync(Guid variant, VariantContentInput input)
    {
        await using var db = harness.NewContext();
        var result = await new VariantContentHandlers(db, new CatalogImportHarness.Admin()).Handle(new SetVariantContentCommand(variant, input), default);
        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Description : null);
    }

    private static Dictionary<string, IReadOnlyList<string>> Pick(Seeded seed, params string[] values) => new() { [seed.Key] = values };

    private async Task<Dictionary<string, int>> CountsAsync(Seeded seed)
    {
        await using var db = harness.NewContext();
        var facets = await new GetProductFacetsQueryHandler(db).Handle(new GetProductFacetsQuery(null, null, null), default);
        return facets.Value.FirstOrDefault(f => f.Key == seed.Key)?.Options.ToDictionary(o => o.Value, o => o.Count) ?? [];
    }

    private static async Task<bool> FoundAsync(CatalogDbContext db, Seeded seed, string value) =>
        await (await ProductOffers.ResolveAsync(db, new OfferFilter(Pick(seed, value)), default)).Apply(db.Products).AnyAsync(p => p.Id == seed.Product);

    [Fact]
    public async Task Filters_UseWhatEachVariantSays_AndTheProductsAnswerForTheRest()
    {
        var seed = await SeedAsync();
        await SaveAsync(seed.A, new() { Filters = Pick(seed, "racing") });
        await using (var db = harness.NewContext())
        {
            Assert.True(await FoundAsync(db, seed, "action")); // B still follows the product
            Assert.True(await FoundAsync(db, seed, "racing"));
        }

        var counts = await CountsAsync(seed);
        Assert.Equal((1, 1), (counts["action"], counts["racing"]));

        // Its own answer is "none": the product's value no longer describes anything on sale.
        await SaveAsync(seed.A, new() { Filters = Pick(seed) });
        await SaveAsync(seed.B, new() { Filters = Pick(seed, "racing") });
        await using (var db = harness.NewContext())
        {
            Assert.False(await FoundAsync(db, seed, "action"));
            Assert.True(await FoundAsync(db, seed, "racing"));
        }

        Assert.False((await CountsAsync(seed)).ContainsKey("action"));

        // Following again.
        await SaveAsync(seed.A, new());
        await using var again = harness.NewContext();
        Assert.True(await FoundAsync(again, seed, "action"));
    }

    [Fact]
    public async Task AVariantsOwnCategory_ListsTheProductThere_CountsIt_AndProtectsTheCategory()
    {
        var seed = await SeedAsync();
        async Task<bool> InOther(ProductStatus? status)
        {
            await using var db = harness.NewContext();
            return await ProductQueryFilters.ApplyBaseFilters(db.Products, null, seed.Other, status, db: db).AnyAsync(p => p.Id == seed.Product);
        }

        Assert.False(await InOther(ProductStatus.Active));
        await SaveAsync(seed.A, new() { CategoryId = seed.Other });
        Assert.True(await InOther(ProductStatus.Active));
        await using (var db = harness.NewContext())
        {
            var tree = await new GetCategoryTreeQueryHandler(db).Handle(new GetCategoryTreeQuery(), default);
            Assert.Equal(1, tree.Value.Single(c => c.Id == seed.Other).ProductCount);
            Assert.True((await new DeleteCategoryCommandHandler(db).Handle(new DeleteCategoryCommand(seed.Other), default)).IsFailure);
            (await db.ProductVariants.SingleAsync(v => v.Id == seed.A)).Deactivate();
            await db.SaveChangesAsync();
        }

        Assert.False(await InOther(ProductStatus.Active)); // customers can't buy it there
        Assert.True(await InOther(null));
    }

    [Fact]
    public async Task UsageOfAFilter_CountsVariantsThatAnswerForThemselves_UntilTheyAreDeleted()
    {
        var seed = await SeedAsync();
        await using var db = harness.NewContext();
        async Task<(int Filter, int Action, int Racing)> UsageAsync()
        {
            await using var read = harness.NewContext();
            var all = await new GetFilterDefinitionsQueryHandler(read).Handle(new GetFilterDefinitionsQuery(), default);
            var filter = all.Value.Single(f => f.Id == seed.Filter);
            return (filter.ProductCount, filter.Values.Single(v => v.Value == "action").ProductCount, filter.Values.Single(v => v.Value == "racing").ProductCount);
        }

        Assert.Equal((1, 1, 0), await UsageAsync());
        await SaveAsync(seed.A, new() { CategoryId = seed.Other, Filters = Pick(seed, "racing") });
        Assert.Equal((1, 1, 1), await UsageAsync());

        // Deleted for good: its answers and its category no longer hold anything.
        (await db.ProductVariants.SingleAsync(v => v.Id == seed.A)).SoftDelete();
        await db.SaveChangesAsync();
        Assert.Equal((1, 1, 0), await UsageAsync());
        Assert.False((await CountsAsync(seed)).GetValueOrDefault("racing") > 0);
        await using var fresh = harness.NewContext();
        Assert.True((await new DeleteCategoryCommandHandler(fresh).Handle(new DeleteCategoryCommand(seed.Other), default)).IsSuccess);
    }

    [Fact]
    public async Task Search_FindsAVariantsOwnName()
    {
        var seed = await SeedAsync();
        await SaveAsync(seed.A, new() { NameEn = "Zanzibar special", NameAr = "زنجبار" });
        await using var db = harness.NewContext();
        Assert.True(await ProductQueryFilters.ApplyBaseFilters(db.Products, "zanzibar", null, null, db: db).AnyAsync(p => p.Id == seed.Product));
        Assert.True(await ProductQueryFilters.ApplyBaseFilters(db.Products, "زنجبار", null, null, db: db).AnyAsync(p => p.Id == seed.Product));
    }

    [Fact]
    public async Task Content_IsReadNextToWhatItWouldFollow_AndCleaned()
    {
        var seed = await SeedAsync();
        await SaveAsync(seed.A, new()
        {
            NameEn = " Own ", DescriptionEn = "Mine", AdditionalDescriptionAr = "<p>نص</p><script>alert(1)</script>", ImageUrl = "/uploads/a.png",
            CategoryIds = [], CollectionIds = null, Limits = new(3, null, true, false),
        });
        await using var db = harness.NewContext();
        var read = (await new VariantContentHandlers(db, new CatalogImportHarness.Admin()).Handle(new GetVariantContentQuery(seed.A), default)).Value;
        Assert.Equal(("Own", "Mine", "<p>نص</p>", "/uploads/a.png"), (read.Own.NameEn, read.Own.DescriptionEn, read.Own.AdditionalDescriptionAr, read.Own.ImageUrl));
        Assert.Empty(read.Own.CategoryIds!);
        Assert.Null(read.Own.CollectionIds);
        Assert.Equal(new VariantLimitsDto(3, null, true, false), read.Own.Limits);
        Assert.Equal(($"Pack {seed.Tag}", "Pack text", (Guid?)seed.Category), (read.Inherited.NameEn, read.Inherited.DescriptionEn, read.Inherited.CategoryId));
        Assert.Equal(["action"], read.Inherited.Filters![seed.Key]);
        Assert.Empty(read.Own.Filters!);

        async Task Refused(VariantContentInput input)
        {
            await using var fresh = harness.NewContext();
            Assert.True((await new VariantContentHandlers(fresh, new CatalogImportHarness.Admin()).Handle(new SetVariantContentCommand(seed.A, input), default)).IsFailure);
        }

        await Refused(new() { CategoryId = Guid.NewGuid() });
        await Refused(new() { Filters = Pick(seed, "nope") });
        await Refused(new() { ImageUrl = "javascript:alert(1)" });
        await Refused(new() { NameEn = new string('x', 201) });
        await Refused(new() { Limits = new(0, null, false, false) });
    }

    [Fact]
    public async Task DeletingAFilter_TakesTheVariantsAnswersWithIt_AndACopyKeepsThem()
    {
        var seed = await SeedAsync();
        await SaveAsync(seed.A, new() { NameEn = "Own", Filters = Pick(seed, "racing"), CategoryId = seed.Other });
        Guid copy;
        await using (var db = harness.NewContext())
        {
            copy = (await new DuplicateProductVariantCommandHandler(db, new CatalogImportHarness.Admin()).Handle(new DuplicateProductVariantCommand(seed.A, null), default)).Value;
        }

        await using (var db = harness.NewContext())
        {
            var made = await db.ProductVariants.Include(v => v.FilterValues).SingleAsync(v => v.Id == copy);
            Assert.Equal(("Own", (Guid?)seed.Other, 1), (made.NameEn, made.CategoryId, made.FilterValues.Count));
            Assert.True((await new DeleteFilterDefinitionCommandHandler(db).Handle(new DeleteFilterDefinitionCommand(seed.Filter), default)).IsSuccess);
        }

        await using var check = harness.NewContext();
        Assert.False(await check.VariantFilters.AnyAsync(f => f.FilterId == seed.Filter));
        Assert.False(await check.VariantFilterValues.AnyAsync(f => f.FilterId == seed.Filter));
    }

    [Fact]
    public async Task AnOldLink_LeadsToWhereTheVariantsWent_WhileTheProductIsEmpty()
    {
        var seed = await SeedAsync();
        Guid target;
        await using (var db = harness.NewContext())
        {
            var product = Product.Create("هدف", $"Target {seed.Tag}", "", "", 5m, seed.Category);
            product.Activate();
            db.Add(product);
            (await db.Products.SingleAsync(p => p.Id == seed.Product)).SetMovedTo(product.Id);
            await db.SaveChangesAsync();
            target = product.Id;
        }

        async Task<Guid> OpenAsync()
        {
            await using var db = harness.NewContext();
            return (await new GetProductByIdQueryHandler(db, new CatalogImportHarness.Admin(), new Shopper(), new Everyone()).Handle(new GetProductByIdQuery(seed.Product), default)).Value.Id;
        }

        Assert.Equal(seed.Product, await OpenAsync()); // it still sells something itself
        await using (var db = harness.NewContext())
        {
            foreach (var variant in await db.ProductVariants.Where(v => v.ProductId == seed.Product).ToListAsync())
            {
                variant.MoveToProduct(target, null, 0);
            }

            (await db.Products.SingleAsync(p => p.Id == seed.Product)).Archive();
            await db.SaveChangesAsync();
        }

        Assert.Equal(target, await OpenAsync());
    }
}
