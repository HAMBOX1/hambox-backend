using ClosedXML.Excel;
using HAMBOX.Modules.Catalog.Application.Features.ImportExport;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Catalog.Infrastructure.Packaging;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.IntegrationTests.Catalog;

/// <summary>The Pricing sheet: an untouched export changes nothing, an edit changes only that price, and nothing unsafe gets through.</summary>
public sealed class CatalogPricingSheetTests(CatalogImportHarness harness, Xunit.Abstractions.ITestOutputHelper output) : IClassFixture<CatalogImportHarness>
{
    private static readonly CatalogPackageOptions WithCosts = new(IncludeSuppliers: true);

    private sealed record Seeded(string Tag, Guid ProductId, string Full, string Inherits, string Odd, string Legacy);

    /// <summary>Four variants: every price and a whole-day sale; the product's own price; a sale with times of day; and old zero prices.</summary>
    private async Task<Seeded> SeedAsync()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = harness.NewContext();
        var category = Category.Create("ف", $"Cat {tag}", $"cat-{tag.ToLowerInvariant()}");
        var product = Product.Create("م", $"Game {tag}", "و", "d", 33m, category.Id);
        var full = ProductVariant.Create(product.Id, $"FULL-{tag}", priceOverride: 20m, comparePrice: 50m);
        full.SetCostPrice(8.25m);
        full.SetMemberPrice(17m);
        full.SetSale(15m, Utc(2027, 1, 1), Utc(2027, 1, 31, 23, 59, 59));
        full.Activate();
        var inherits = ProductVariant.Create(product.Id, $"INH-{tag}");
        var odd = ProductVariant.Create(product.Id, $"ODD-{tag}", priceOverride: 40m);
        odd.SetSale(30m, Utc(2027, 2, 1, 13, 30), Utc(2027, 3, 1));
        var legacy = ProductVariant.Create(product.Id, $"OLD-{tag}", priceOverride: 10m);
        legacy.SetMemberPrice(0m);
        db.AddRange(category, product, full, inherits, odd, legacy);
        await db.SaveChangesAsync();
        return new Seeded(tag, product.Id, full.Sku, inherits.Sku, odd.Sku, legacy.Sku);
    }

    private static DateTimeOffset Utc(int y, int m, int d, int h = 0, int min = 0, int s = 0) => new(y, m, d, h, min, s, TimeSpan.Zero);

    private async Task<string> SnapshotAsync(Seeded seed)
    {
        await using var db = harness.NewContext();
        var variants = await db.ProductVariants.AsNoTracking().Where(v => v.ProductId == seed.ProductId).OrderBy(v => v.Sku).ToListAsync();
        return string.Join('\n', variants.Select(v =>
            $"{v.Sku}|{v.PriceOverride}|{v.CostPrice}|{v.MemberPrice}|{v.ComparePrice}|{v.SalePrice}|{v.SaleStartsOn:O}|{v.SaleEndsOn:O}|{v.Status}"));
    }

    private async Task<ProductVariant> VariantAsync(string sku)
    {
        await using var db = harness.NewContext();
        return await db.ProductVariants.AsNoTracking().SingleAsync(v => v.Sku == sku);
    }

    private Task<byte[]> ExportAsync(Seeded seed, CatalogPackageOptions? options = null) =>
        harness.ExportSheetAsync(CatalogImportEntityType.Pricing, [seed.ProductId], options: options ?? WithCosts);

    private Task<CatalogImportHarness.ImportOutcome> ImportAsync(byte[] file, bool seesCosts = true) =>
        harness.ImportAsync(file, CatalogImportEntityType.Pricing, seesCosts: seesCosts);

    private static byte[] Edit(byte[] file, string sku, params (string Header, XLCellValue Value)[] cells)
    {
        using var workbook = new XLWorkbook(new MemoryStream(file));
        var sheet = workbook.Worksheet("Pricing");
        int Column(string header) => sheet.Row(2).CellsUsed().First(c => c.GetString() == header).Address.ColumnNumber;
        var row = sheet.RowsUsed().First(r => r.Cell(Column("SKU")).GetString() == sku);
        foreach (var (header, value) in cells)
        {
            row.Cell(Column(header)).Value = value;
        }

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static Dictionary<string, string> Cells(params (string Header, string Value)[] cells) => cells.ToDictionary(c => c.Header, c => c.Value);

    private static byte[] Row(params (string Header, string Value)[] cells) =>
        CatalogImportHarness.Sheet("Pricing", cells.ToDictionary(c => c.Header, c => c.Value));

    [Fact]
    public async Task TheExport_IsOnlyThePricingSheet_WithTheTemplatesColumns_AndThePriceEachVariantSellsAt()
    {
        var seed = await SeedAsync();

        using var workbook = new XLWorkbook(new MemoryStream(await ExportAsync(seed)));

        Assert.Equal(["Pricing", "Instructions"], workbook.Worksheets.Select(s => s.Name));
        var sheet = workbook.Worksheet("Pricing");
        Assert.Equal(ClientSheetsWriter.PricingHeaders, sheet.Row(2).CellsUsed().Select(c => c.GetString()));
        Assert.Equal(4, sheet.RowsUsed().Count() - 2);
        var inherits = sheet.RowsUsed().Single(r => r.Cell(12).GetString() == seed.Inherits);
        Assert.Equal((33d, $"Game {seed.Tag}"), (inherits.Cell(4).GetDouble(), inherits.Cell(1).GetString()));
    }

    [Fact]
    public async Task WithoutTheCostOption_TheCostColumnIsEmpty()
    {
        var seed = await SeedAsync();

        using var workbook = new XLWorkbook(new MemoryStream(await ExportAsync(seed, new CatalogPackageOptions())));

        Assert.All(workbook.Worksheet("Pricing").RowsUsed().Skip(2), r => Assert.True(r.Cell(3).IsEmpty()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReimportingTheExport_ChangesNothing(bool seesCosts)
    {
        var seed = await SeedAsync();
        var before = await SnapshotAsync(seed);

        var outcome = await ImportAsync(await ExportAsync(seed, seesCosts ? WithCosts : new CatalogPackageOptions()), seesCosts);

        outcome.AssertCompleted();
        Assert.Equal((0, 4), (outcome.Report.UpdatedCount, outcome.Report.DuplicateCount));
        Assert.Empty(outcome.Report.Warnings);
        Assert.Equal(before, await SnapshotAsync(seed));
    }

    [Fact]
    public async Task EditingOnePrice_ChangesOnlyThatPrice_AndThePreviewSaysWhat()
    {
        var seed = await SeedAsync();
        var before = await SnapshotAsync(seed);

        var outcome = await ImportAsync(Edit(await ExportAsync(seed), seed.Full, ("Elite Price", 16)));

        outcome.AssertCompleted();
        var row = outcome.Report.Rows.Single(r => r.Status == CatalogImportRowStatus.Updated);
        Assert.Equal([("ElitePrice", "17.00", "16.00")], row.Changes!.Select(c => (c.Field, c.Before, c.After)));
        Assert.Equal(before.Replace("|17.00|", "|16.00|"), await SnapshotAsync(seed));
    }

    [Fact]
    public async Task ChangingASalePrice_KeepsItsTimesOfDay()
    {
        var seed = await SeedAsync();

        (await ImportAsync(Edit(await ExportAsync(seed), seed.Odd, ("Sale Price", 29)))).AssertCompleted();

        var variant = await VariantAsync(seed.Odd);
        Assert.Equal((29m, Utc(2027, 2, 1, 13, 30), Utc(2027, 3, 1)), (variant.SalePrice!.Value, variant.SaleStartsOn!.Value, variant.SaleEndsOn!.Value));
    }

    [Fact]
    public async Task ASaleEndDay_CoversTheWholeDay_AndDatesAloneMoveACurrentSale()
    {
        var seed = await SeedAsync();

        (await ImportAsync(Row(("SKU", seed.Full), ("Currency", "USD"), ("Sale End", "2027-02-10")))).AssertCompleted();

        var variant = await VariantAsync(seed.Full);
        Assert.Equal((15m, Utc(2027, 1, 1), Utc(2027, 2, 10, 23, 59, 59)), (variant.SalePrice!.Value, variant.SaleStartsOn!.Value, variant.SaleEndsOn!.Value));
    }

    [Theory]
    [InlineData("Sale Price", "0", "Sale Price must be greater than zero")]
    [InlineData("Elite Price", "0", "Elite Price must be greater than zero")]
    [InlineData("Normal Price", "-1", "Normal Price must be greater than zero")]
    [InlineData("Normal Price", "15", "current sale price")]
    [InlineData("Normal Price", "9", "current sale price")]
    [InlineData("Sale Price", "20", "lower than the Normal Price")]
    [InlineData("Cost Price", "-3", "Cost Price")]
    public async Task APriceThatCannotBeSold_IsRefused(string column, string value, string message)
    {
        var seed = await SeedAsync();
        var before = await SnapshotAsync(seed);

        var outcome = await ImportAsync(Row(("SKU", seed.Full), ("Currency", "USD"), (column, value)));

        Assert.Contains(message, outcome.Report.Rows.Single().Errors.Single());
        Assert.Equal(before, await SnapshotAsync(seed));
    }

    [Fact]
    public async Task AnAmountThatConvertsToNothing_IsRefused()
    {
        var seed = await SeedAsync();

        var outcome = await ImportAsync(Row(("SKU", seed.Inherits), ("Currency", "SAR"), ("Elite Price", "0.01")));

        Assert.Contains("greater than zero", outcome.Report.Rows.Single().Errors.Single());
    }

    [Fact]
    public async Task AnotherCurrency_IsShownConverted_AndRunningItAgainChangesNothing()
    {
        var seed = await SeedAsync();
        var file = Row(("SKU", seed.Full), ("Currency", "SAR"), ("Normal Price", "100"), ("Cost Price", "33"));

        var outcome = await ImportAsync(file);

        outcome.AssertCompleted();
        var change = Assert.Single(outcome.Report.Rows.Single().Changes!); // the cost is 8.25 already
        Assert.Equal(("NormalPrice", "20.00", "25.00 (100.00 SAR)"), (change.Field, change.Before, change.After));
        Assert.Equal(25m, (await VariantAsync(seed.Full)).PriceOverride);
        Assert.Equal(CatalogImportRowStatus.Duplicate, (await ImportAsync(file)).Report.Rows.Single().Status);
    }

    [Fact]
    public async Task ACurrencyWithoutARate_IsRefusedInThePreview()
    {
        var seed = await SeedAsync();

        var outcome = await ImportAsync(Row(("SKU", seed.Full), ("Currency", "EGP"), ("Normal Price", "100")));

        Assert.Contains("exchange rate", outcome.Report.Rows.Single().Errors.Single());
    }

    [Fact]
    public async Task ABlankCurrency_IsNotTakenAsDollars_AndARowWithoutASkuIsReported()
    {
        var seed = await SeedAsync();

        var currency = await ImportAsync(Row(("SKU", seed.Full), ("Currency", ""), ("Normal Price", "100")));
        var sku = await ImportAsync(Row(("SKU", ""), ("Currency", "USD"), ("Normal Price", "100")));

        Assert.Contains("Currency", currency.Report.Rows.Single().Errors.Single());
        Assert.Contains("SKU", sku.Report.Rows.Single().Errors.Single());
    }

    [Fact]
    public async Task AProblem_NamesTheRowSeenInExcel()
    {
        var seed = await SeedAsync();

        var outcome = await ImportAsync(Edit(await ExportAsync(seed), seed.Full, ("Elite Price", 0)));

        using var workbook = new XLWorkbook(new MemoryStream(await ExportAsync(seed)));
        var expected = workbook.Worksheet("Pricing").RowsUsed().Single(r => r.Cell(12).GetString() == seed.Full).RowNumber();
        Assert.Equal(expected, outcome.Report.Rows.Single(r => r.Status == CatalogImportRowStatus.Invalid).RowNumber);
    }

    [Fact]
    public async Task StaffWhoCannotSeeCosts_CannotSetThem_AndAreNotToldThem()
    {
        var seed = await SeedAsync();
        var before = await SnapshotAsync(seed);

        var outcome = await ImportAsync(Row(("SKU", seed.Full), ("Currency", "USD"), ("Cost Price", "1")), seesCosts: false);

        var row = outcome.Report.Rows.Single();
        Assert.Contains("Cost Price", row.Errors.Single());
        Assert.DoesNotContain("8.25", string.Join(' ', row.Errors) + string.Join(' ', (row.Changes ?? []).Select(c => c.Before)));
        Assert.Equal(before, await SnapshotAsync(seed));
    }

    [Fact]
    public async Task ClearFields_EndsASale_AndEmptiesElitePrices_ButNeverTheNormalPrice()
    {
        var seed = await SeedAsync();

        (await ImportAsync(Row(("SKU", seed.Full), ("Currency", "USD"), ("ClearFields", "Sale Price; Elite Price; Compare-at Price")))).AssertCompleted();
        var refused = await ImportAsync(Row(("SKU", seed.Full), ("Currency", "USD"), ("ClearFields", "Normal Price")));

        var variant = await VariantAsync(seed.Full);
        Assert.Equal((null, null, null, null, 20m), (variant.SalePrice, variant.SaleStartsOn, variant.MemberPrice, variant.ComparePrice, variant.PriceOverride));
        Assert.Contains("Normal Price", refused.Report.Rows.Single().Errors.Single());
    }

    [Fact]
    public async Task TheCompareAtPrice_IsImported()
    {
        var seed = await SeedAsync();

        (await ImportAsync(Edit(await ExportAsync(seed), seed.Full, ("Compare-at Price", 60)))).AssertCompleted();

        Assert.Equal(60m, (await VariantAsync(seed.Full)).ComparePrice);
    }

    [Fact]
    public async Task ANewSalePriceWithBlankDates_KeepsTheSalesDates_UntilClearFieldsEmptiesThem()
    {
        var seed = await SeedAsync();

        (await ImportAsync(Row(("SKU", seed.Full), ("Currency", "USD"), ("Sale Price", "14"), ("Sale Start", ""), ("Sale End", "")))).AssertCompleted();
        var kept = await VariantAsync(seed.Full);
        (await ImportAsync(Row(("SKU", seed.Full), ("Currency", "USD"), ("ClearFields", "Sale Start; Sale End")))).AssertCompleted();
        var open = await VariantAsync(seed.Full);

        Assert.Equal((14m, Utc(2027, 1, 1), Utc(2027, 1, 31, 23, 59, 59)), (kept.SalePrice!.Value, kept.SaleStartsOn!.Value, kept.SaleEndsOn!.Value));
        Assert.Equal((14m, null, null), (open.SalePrice, open.SaleStartsOn, open.SaleEndsOn));
    }

    [Fact]
    public async Task ANewSalePrice_OnASaleThatHasEnded_AsksForItsDates()
    {
        var seed = await SeedAsync();
        await using (var db = harness.NewContext())
        {
            (await db.ProductVariants.SingleAsync(v => v.Sku == seed.Full)).SetSale(15m, Utc(2026, 1, 1), Utc(2026, 1, 31, 23, 59, 59));
            await db.SaveChangesAsync();
        }

        var refused = await ImportAsync(Row(("SKU", seed.Full), ("Currency", "USD"), ("Sale Price", "14")));
        Assert.Contains("ended on 2026-01-31", refused.Report.Rows.Single().Errors.Single());

        (await ImportAsync(Row(("SKU", seed.Full), ("Currency", "USD"), ("Sale Price", "14"), ("ClearFields", "Sale Start; Sale End")))).AssertCompleted();
        Assert.Equal((14m, null), ((await VariantAsync(seed.Full)).SalePrice, (await VariantAsync(seed.Full)).SaleEndsOn));
    }

    [Fact]
    public async Task UndoingAPriceImport_BringsBackEveryPriceAndDate()
    {
        var seed = await SeedAsync();
        var before = await SnapshotAsync(seed);

        (await ImportAsync(CatalogImportHarness.Sheet("Pricing",
            Cells(("SKU", seed.Full), ("Currency", "USD"), ("Compare-at Price", ""), ("ClearFields", "Sale Price; Elite Price; Compare-at Price; Cost Price")),
            Cells(("SKU", seed.Odd), ("Currency", "USD"), ("Compare-at Price", "70"), ("ClearFields", "Sale End"))))).AssertCompleted();
        Assert.NotEqual(before, await SnapshotAsync(seed));

        await UndoLastAsync();
        Assert.Equal(before, await SnapshotAsync(seed));
    }

    private async Task UndoLastAsync()
    {
        await using var db = harness.NewContext();
        await harness.RestoreAsync(new((await db.CatalogOperations.OrderByDescending(o => o.OccurredOnUtc).FirstAsync()).Id));
    }

    [Fact]
    public async Task TenThousandPrices_RoundTripWithoutAChange_AndAreUpdated()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        List<Guid> ids = [];
        await using (var db = harness.NewContext())
        {
            var category = Category.Create("ف", $"Big {tag}", $"big-{tag}");
            db.Add(category);
            for (var p = 0; p < 2000; p++)
            {
                var product = Product.Create("م", $"Big {p} {tag}", "و", "d", 33m, category.Id);
                ids.Add(product.Id);
                db.Add(product);
                for (var v = 0; v < 5; v++)
                {
                    var variant = ProductVariant.Create(product.Id, $"BIG-{tag}-{p}-{v}", priceOverride: 20m + v);
                    variant.SetSale(15m, Utc(2027, 1, 1), Utc(2027, 1, 31, 23, 59, 59));
                    db.Add(variant);
                }
            }

            await db.SaveChangesAsync();
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var file = await harness.ExportSheetAsync(CatalogImportEntityType.Pricing, [.. ids], options: WithCosts);
        var exported = clock.Elapsed;
        clock.Restart();
        var same = await ImportAsync(file);
        var unchanged = clock.Elapsed;
        same.AssertCompleted();
        Assert.Equal((10_000, 0), (same.Report.Rows.Count, same.Summary!.UpdatedCount));

        using var workbook = new XLWorkbook(new MemoryStream(file));
        var sheet = workbook.Worksheet("Pricing");
        var column = sheet.Row(2).CellsUsed().First(c => c.GetString() == "Sale Price").Address.ColumnNumber;
        foreach (var row in sheet.RowsUsed().Skip(2))
        {
            row.Cell(column).Value = 14;
        }

        using var edited = new MemoryStream();
        workbook.SaveAs(edited);
        clock.Restart();
        var changed = await ImportAsync(edited.ToArray());
        changed.AssertCompleted();
        Assert.Equal(10_000, changed.Summary!.UpdatedCount);
        output.WriteLine($"10,000 prices: export {exported.TotalSeconds:0.0}s, unchanged import {unchanged.TotalSeconds:0.0}s, update {clock.Elapsed.TotalSeconds:0.0}s");
    }
}
