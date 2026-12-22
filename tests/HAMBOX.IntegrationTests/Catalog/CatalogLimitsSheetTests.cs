using ClosedXML.Excel;
using HAMBOX.Modules.Catalog.Application.Features.History;
using HAMBOX.Modules.Catalog.Application.Features.ImportExport;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.IntegrationTests.Catalog;

/// <summary>Purchase limits in the Products sheet: the product's own, and a variant's when it does not follow its product.</summary>
public sealed class CatalogLimitsSheetTests(CatalogImportHarness harness) : IClassFixture<CatalogImportHarness>
{
    private sealed record Seeded(Guid Product, string ParentSku, string Follows, string Own);

    /// <summary>A product limited to 5 an order, reviewed by hand, with a variant that follows it and one with no maximum of its own.</summary>
    private async Task<Seeded> SeedAsync()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var db = harness.NewContext();
        var category = Category.Create("ت", $"C {tag}", $"c-{tag}");
        var product = Product.Create("م", $"P {tag}", "d", "d", 5m, category.Id);
        product.SetParentSku($"PAR-{tag}");
        product.SetPurchaseControls(5, null, true);
        var follows = ProductVariant.Create(product.Id, $"F-{tag}");
        var own = ProductVariant.Create(product.Id, $"O-{tag}");
        own.SetLimits(null, 2, false, true);
        db.AddRange(category, product, follows, own);
        await db.SaveChangesAsync();
        return new Seeded(product.Id, product.ParentSku!, follows.Sku, own.Sku);
    }

    private static Dictionary<string, string> Variant(string sku, string parent, params (string Header, string Value)[] cells) =>
        cells.Append(("SKU", sku)).Append(("RecordType", "Variant")).Append(("ParentSKU", parent)).ToDictionary(c => c.Item1, c => c.Item2);

    private static Dictionary<string, string> Parent(string sku, params (string Header, string Value)[] cells) =>
        cells.Append(("SKU", sku)).Append(("RecordType", "Parent")).ToDictionary(c => c.Item1, c => c.Item2);

    private async Task<string> LimitsAsync(string sku)
    {
        await using var db = harness.NewContext();
        if (await db.ProductVariants.AsNoTracking().FirstOrDefaultAsync(v => v.Sku == sku) is { } v)
        {
            return v.HasOwnLimits ? $"{v.MaxQuantityPerOrder}/{v.MaxQuantityPerUserPerDay}/{v.RequiresManualReview}/{v.ExemptMembersFromPurchaseLimits}" : "follows";
        }

        var p = await db.Products.AsNoTracking().SingleAsync(x => x.ParentSku == sku);
        return $"{p.MaxQuantityPerOrder}/{p.MaxQuantityPerUserPerDay}/{p.RequiresManualReview}/{p.ExemptMembersFromPurchaseLimits}";
    }

    private static List<Dictionary<string, string>> Read(byte[] file)
    {
        using var workbook = new XLWorkbook(new MemoryStream(file));
        var ws = workbook.Worksheet("Products");
        var headers = ws.Row(1).CellsUsed().Select(c => c.GetString()).ToList();
        return ws.RowsUsed().Skip(1).Select(r => headers.Select((h, i) => (h, r.Cell(i + 1).GetString())).ToDictionary(x => x.h, x => x.Item2)).ToList();
    }

    [Fact]
    public async Task TheExport_CarriesTheLimits_AndComesBackUnchanged()
    {
        var seed = await SeedAsync();

        var file = await harness.ExportAsync(seed.Product);

        var rows = Read(file).ToDictionary(r => r["SKU"]);
        string Cells(string sku) => string.Join("/", new[] { "MaxPerOrder", "MaxPerDay", "ManualReview", "EliteExempt" }.Select(c => rows[sku][c]));
        Assert.Equal("5//yes/no", Cells(seed.ParentSku));
        Assert.Equal("///", Cells(seed.Follows));
        Assert.Equal("(none)/2/no/yes", Cells(seed.Own));
        Assert.Contains("PurchaseLimits", rows[seed.Own]["OwnFields"]);

        var outcome = await harness.ImportAsync(file);

        outcome.AssertCompleted();
        Assert.All(outcome.Report.Rows, r => Assert.Equal(CatalogImportRowStatus.Duplicate, r.Status));
        Assert.Equal(("5//True/False", "follows", "/2/False/True"), (await LimitsAsync(seed.ParentSku), await LimitsAsync(seed.Follows), await LimitsAsync(seed.Own)));
    }

    [Fact]
    public async Task OneLimitOnAFollowingVariant_KeepsTheOthersItFollowed()
    {
        var seed = await SeedAsync();

        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(Variant(seed.Follows, seed.ParentSku, ("MaxPerDay", "3"))));

        outcome.AssertCompleted();
        Assert.Equal("5/3/True/False", await LimitsAsync(seed.Follows)); // the manual review of its product is not lost
        var changes = outcome.Report.Rows.Single(r => r.EntityType == "Variant").Changes!;
        Assert.Equal(["MaxPerOrder", "MaxPerDay", "ManualReview", "EliteExempt"], changes.Select(c => c.Field));
        Assert.Equal((null, "3"), (changes[1].Before, changes[1].After));
        Assert.Equal("5//True/False", await LimitsAsync(seed.ParentSku));
    }

    [Fact]
    public async Task TheFilesOwnParentRow_IsWhatAFollowingVariantStartsFrom()
    {
        var seed = await SeedAsync();

        (await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Parent(seed.ParentSku, ("MaxPerOrder", "9")), Variant(seed.Follows, seed.ParentSku, ("EliteExempt", "yes"))))).AssertCompleted();

        Assert.Equal("9//True/False", await LimitsAsync(seed.ParentSku));
        Assert.Equal("9//True/True", await LimitsAsync(seed.Follows));
    }

    [Fact]
    public async Task LimitsEqualToTheProducts_LeaveTheVariantFollowing()
    {
        var seed = await SeedAsync();

        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(Variant(seed.Follows, seed.ParentSku, ("MaxPerOrder", "5"), ("ManualReview", "yes"))));

        outcome.AssertCompleted();
        Assert.Equal("follows", await LimitsAsync(seed.Follows));
        Assert.Equal(CatalogImportRowStatus.Duplicate, outcome.Report.Rows.Single(r => r.EntityType == "Variant").Status);
    }

    [Fact]
    public async Task NoneRemovesALimit_AndClearFieldsMakesAVariantFollowAgain()
    {
        var seed = await SeedAsync();

        (await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Parent(seed.ParentSku, ("MaxPerOrder", "(none)"), ("ManualReview", "no")), Variant(seed.Own, seed.ParentSku, ("ClearFields", "PurchaseLimits"))))).AssertCompleted();

        Assert.Equal("//False/False", await LimitsAsync(seed.ParentSku));
        Assert.Equal("follows", await LimitsAsync(seed.Own));
    }

    [Fact]
    public async Task ANewProductAndVariant_GetTheirLimits()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];

        (await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Parent($"N-{tag}", ("NameEN", $"New {tag}"), ("MaxPerOrder", "4")), Variant($"NV-{tag}", $"N-{tag}", ("MaxPerOrder", "1"))))).AssertCompleted();

        Assert.Equal("4//False/False", await LimitsAsync($"N-{tag}"));
        Assert.Equal("1//False/False", await LimitsAsync($"NV-{tag}"));
    }

    [Theory]
    [InlineData("MaxPerOrder", "0")]
    [InlineData("MaxPerOrder", "-2")]
    [InlineData("MaxPerDay", "2.5")]
    [InlineData("MaxPerDay", "many")]
    [InlineData("ManualReview", "maybe")]
    [InlineData("EliteExempt", "(none)")]
    public async Task ABadLimit_IsRefused_ForProductsAndVariants(string column, string value)
    {
        var seed = await SeedAsync();

        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(Parent(seed.ParentSku, (column, value)), Variant(seed.Own, seed.ParentSku, (column, value))));

        Assert.Equal(CatalogPackageJobStatus.Failed, outcome.Status);
        Assert.All(outcome.Report.Rows, r => Assert.Contains(r.Errors, e => e.Contains(column)));
        Assert.Equal(("5//True/False", "/2/False/True"), (await LimitsAsync(seed.ParentSku), await LimitsAsync(seed.Own)));
    }

    [Fact]
    public async Task ImportedLimits_CanBeUndone()
    {
        var seed = await SeedAsync();
        (await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Parent(seed.ParentSku, ("MaxPerOrder", "1")), Variant(seed.Follows, seed.ParentSku, ("MaxPerDay", "1"))))).AssertCompleted();

        await using (var db = harness.NewContext())
        {
            await harness.RestoreAsync(new CatalogRestoreRequest((await db.CatalogOperations.OrderByDescending(o => o.OccurredOnUtc).FirstAsync()).Id));
        }

        Assert.Equal(("5//True/False", "follows"), (await LimitsAsync(seed.ParentSku), await LimitsAsync(seed.Follows)));
    }
}
