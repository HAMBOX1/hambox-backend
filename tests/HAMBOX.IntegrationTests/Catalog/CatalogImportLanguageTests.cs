using HAMBOX.Modules.Catalog.Application.Features.ImportExport;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.IntegrationTests.Catalog;

/// <summary>An admin who works in Arabic gets the same import, checked and run, as one who works in English, and is spoken to in Arabic.</summary>
public sealed class CatalogImportLanguageTests(CatalogImportHarness harness) : FilterListSheetTestBase(harness), IClassFixture<CatalogImportHarness>
{
    private static Dictionary<string, string> Cells(params (string Header, string Value)[] cells) => cells.ToDictionary(c => c.Header, c => c.Value);

    private async Task<(string Tag, string Parent, string Sku)> ProductAsync()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = Harness.NewContext();
        var category = Category.Create("ف", $"Cat {tag}", $"cat-{tag.ToLowerInvariant()}");
        var product = Product.Create("م", $"Game {tag}", "و", "d", 33.5m, category.Id);
        product.SetParentSku($"PAR-{tag}");
        var variant = ProductVariant.Create(product.Id, $"V-{tag}", priceOverride: 1234.5m);
        variant.Activate();
        db.AddRange(category, product, variant);
        await db.SaveChangesAsync();
        return (tag, product.ParentSku!, variant.Sku);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("ar")]
    public async Task WhatWasCheckedIsWhatRuns_WhateverTheAdminsLanguage(string language)
    {
        var (_, parent, sku) = await ProductAsync();

        (await Harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Cells(("SKU", parent), ("RecordType", "Parent"), ("SortOrder", "-4"), ("Status", "Archived")),
            Cells(("SKU", sku), ("RecordType", "Variant"), ("ParentSKU", parent), ("PriceOverride", "2345.75"), ("SortOrder", "1200"), ("LowStockThreshold", "7"))), language: language)).AssertCompleted();

        (await Harness.ImportAsync(CatalogImportHarness.Sheet("Pricing", Cells(
            ("SKU", sku), ("Currency", "SAR"), ("Normal Price", "4000.8"), ("Sale Price", "3000.4"), ("Sale Start", "2027-01-01"), ("Sale End", "2027-01-31"))),
            CatalogImportEntityType.Pricing, language: language)).AssertCompleted();

        await using var db = Harness.NewContext();
        var variant = await db.ProductVariants.AsNoTracking().SingleAsync(v => v.Sku == sku);
        Assert.Equal((1000.2m, 750.1m, new DateTime(2027, 1, 1)), (variant.PriceOverride, variant.SalePrice, variant.SaleStartsOn!.Value.UtcDateTime));

        var seed = await SeedAsync();
        (await Harness.ImportAsync(CatalogImportHarness.Sheet("Filter Lists", Row(seed.LeafSlug, seed.Keys[1], ("Visible", "no"))),
            CatalogImportEntityType.FilterLists, language: language)).AssertCompleted();
    }

    private static void AssertArabic(IEnumerable<string> messages)
    {
        var all = messages.ToList();
        Assert.NotEmpty(all);
        Assert.All(all, m => Assert.Matches("^[^A-Za-z]*[\u0600-\u06FF]", m)); // the sentence starts in Arabic; only sheet words and values are not
    }

    [Fact]
    public async Task AnArabicAdmin_ReadsEveryProblemInArabic_InTheCheckAndInTheResult()
    {
        var (tag, parent, sku) = await ProductAsync();
        var sheet = CatalogImportHarness.ProductSheet(
            Cells(("SKU", parent), ("RecordType", "Parent"), ("Status", "Whatever"), ("PrimaryCategory", "nowhere"), ("SortOrder", "3")),
            Cells(("SKU", $"NEW-{tag}"), ("RecordType", "Parent"), ("NameEN", $"New {tag}"), ("Status", "Active")),
            Cells(("SKU", sku), ("RecordType", "Variant"), ("ParentSKU", $"NEW-{tag}")),
            Cells(("SKU", $"X-{tag}"), ("RecordType", "Variant"), ("Price", "4")));

        var refused = await Harness.ImportAsync(sheet, language: "ar");

        Assert.Equal(CatalogPackageJobStatus.Failed, refused.Status);
        AssertArabic(refused.Report.Rows.SelectMany(r => r.Errors));
        AssertArabic(refused.Report.Warnings);
        AssertArabic([refused.Error!]);

        var partial = await Harness.ImportAsync(sheet, language: "ar", allowPartial: true);
        Assert.Equal(CatalogPackageJobStatus.Completed, partial.Status);
        AssertArabic(partial.Summary!.Errors);
    }

    [Fact]
    public async Task TheLanguageCanChangeBetweenTheCheckAndTheRun()
    {
        var seed = await SeedAsync();
        var outcome = await Harness.ImportAsync(
            CatalogImportHarness.Sheet("Filter Lists", Row(seed.LeafSlug, seed.Keys[1], ("Visible", "no"))),
            CatalogImportEntityType.FilterLists, language: "ar", runLanguage: "en");

        outcome.AssertCompleted();
        Assert.StartsWith("موروثة من", Result(outcome).Changes!.Single(c => c.Field == "FilterList").Before);
    }
}
