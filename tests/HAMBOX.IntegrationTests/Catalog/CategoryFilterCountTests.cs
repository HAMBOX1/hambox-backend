using HAMBOX.Modules.Catalog.Application.Features.Categories.CategoryFilters;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;

namespace HAMBOX.IntegrationTests.Catalog;

/// <summary>The counts beside each filter in the admin's filter lists.</summary>
public sealed class CategoryFilterCountTests(CatalogImportHarness harness) : IClassFixture<CatalogImportHarness>
{
    [Fact]
    public async Task Counts_CoverSubcategoriesAndVariants_AndTellHowManyArePublished()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var db = harness.NewContext();
        var parent = Category.Create("أ", $"Xbox {tag}", $"x-{tag}");
        var child = Category.Create("ب", $"Games {tag}", $"g-{tag}");
        child.SetParent(parent.Id);
        var filter = FilterDefinition.Create($"mode-{tag}", "Mode", null);
        var solo = FilterValue.Create(filter.Id, "solo", "Solo", null, 0);
        var live = Product.Create("م", $"Live {tag}", "d", "d", 5m, child.Id);
        live.Activate();
        var draft = Product.Create("م", $"Draft {tag}", "d", "d", 5m, child.Id);
        var plain = Product.Create("م", $"Plain {tag}", "d", "d", 5m, child.Id);
        var variant = ProductVariant.Create(draft.Id, $"V-{tag}");
        variant.SetFilter(filter.Id, [solo.Id]);
        db.AddRange(parent, child, filter, solo, live, draft, plain, variant,
            ProductFilterValue.Create(live.Id, filter.Id, solo.Id),
            ProductOptionGroup.Create(plain.Id, $"size-{tag}", "Size", 0, true), ProductOptionGroup.Create(plain.Id, filter.Key, "Mode", 1, true));
        await db.SaveChangesAsync();

        var config = (await new GetCategoryFilterConfigQueryHandler(db).Handle(new GetCategoryFilterConfigQuery(parent.Id), CancellationToken.None)).Value;

        var counts = config.AvailableGroups.Where(g => g.GroupKey.EndsWith(tag)).ToDictionary(g => g.GroupKey, g => (g.ProductCount, g.PublishedCount));
        Assert.Equal((3, 1), counts[filter.Key]); // also when a product has an option group of the same key
        Assert.Equal((1, 0), counts[$"size-{tag}"]);
    }
}
