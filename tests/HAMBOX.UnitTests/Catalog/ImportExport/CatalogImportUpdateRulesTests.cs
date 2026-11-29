using ClosedXML.Excel;
using HAMBOX.Modules.Catalog.Application.Features.ImportExport;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Catalog.Infrastructure.BackgroundJobs;
using HAMBOX.UnitTests.Catalog.Inventory.VariantLifecycle;

namespace HAMBOX.UnitTests.Catalog.ImportExport;

public sealed class CatalogImportUpdateRulesTests
{
    private static async Task<(TestCatalogDbContext Db, Product A, Product B, Product C)> SeedAsync()
    {
        var db = TestCatalogDbContextFactory.Create();
        var category = Category.Create("ألعاب", "Games", "games");
        db.Categories.Add(category);
        var a = Product.Create("أ", "Parent A", "d", "d", 10m, category.Id);
        a.SetParentSku("PARENT-A");
        var b = Product.Create("ب", "Parent B", "d", "d", 20m, category.Id);
        b.SetParentSku("PARENT-B");
        var c = Product.Create("ج", "Parent C", "d", "d", 30m, category.Id);
        c.SetParentSku("PARENT-C");
        db.Products.AddRange(a, b, c);
        await db.SaveChangesAsync();
        return (db, a, b, c);
    }

    private static ParsedProductRow ProductRow(
        int rowNumber,
        string importKey,
        string? parentSku,
        CatalogImportOperation operation = CatalogImportOperation.Auto) =>
        new(rowNumber, importKey, importKey, null, null, null, null, "games", null, 0, [], [], ParentSku: parentSku, Operation: operation);

    private static ParsedVariantRow VariantRow(
        int rowNumber,
        string sku,
        string productKey,
        CatalogImportOperation operation = CatalogImportOperation.Auto,
        IReadOnlyList<KeyValuePair<string, string>>? pairs = null) =>
        new(rowNumber, sku, productKey, null, null, null, 5, null, [], null, operation, false, null, pairs, null);

    private static Task<CatalogImportPlan> PlanAsync(TestCatalogDbContext db, params ParsedVariantRow[] variants) =>
        CatalogImportMatcher.BuildPlanAsync(
            ParsedCatalogPackage.Empty with { Variants = variants },
            db,
            CatalogSkuStrategy.UseImportedSku,
            CancellationToken.None);

    [Fact]
    public async Task Matcher_MovingAnExistingVariantRecordsTheParentSkuChange()
    {
        var (db, source, _, _) = await SeedAsync();
        var variant = ProductVariant.Create(source.Id, "V-1", priceOverride: 12m);
        db.ProductVariants.Add(variant);
        await db.SaveChangesAsync();

        var plan = await PlanAsync(db, VariantRow(1, "V-1", "PARENT-B", CatalogImportOperation.Move));

        var row = Assert.Single(plan.Variants);
        Assert.Equal(CatalogImportRowStatus.Move, row.Status);
        Assert.Equal(variant.Id, row.ExistingId);
        var change = Assert.Single(row.Changes!.Where(c => c.Field == "ParentSku"));
        Assert.Equal("PARENT-A", change.Before);
        Assert.Equal("PARENT-B", change.After);
    }

    [Fact]
    public async Task Matcher_ExplicitReplaceReplacesOptionsWithoutMovingTheVariant()
    {
        var (db, source, _, _) = await SeedAsync();
        db.ProductVariants.Add(ProductVariant.Create(source.Id, "V-1"));
        await db.SaveChangesAsync();

        var plan = await PlanAsync(db, VariantRow(1, "V-1", "PARENT-A", CatalogImportOperation.Replace));

        var row = Assert.Single(plan.Variants);
        Assert.Equal(CatalogImportRowStatus.Replace, row.Status);
        Assert.Contains(row.Changes!, c => c.Field == "Options");
        Assert.DoesNotContain(row.Changes!, c => c.Field == "ParentSku");
    }

    [Fact]
    public async Task Matcher_ExplicitSkipLeavesTheVariantUntouched()
    {
        var (db, source, _, _) = await SeedAsync();
        db.ProductVariants.Add(ProductVariant.Create(source.Id, "V-1"));
        await db.SaveChangesAsync();

        var plan = await PlanAsync(db, VariantRow(1, "V-1", "PARENT-A", CatalogImportOperation.Skip));

        var row = Assert.Single(plan.Variants);
        Assert.Equal(CatalogImportRowStatus.Skip, row.Status);
        Assert.Empty(row.Changes!);
    }

    [Fact]
    public async Task Matcher_ExplicitCreateAgainstAnExistingSkuIsInvalid()
    {
        var (db, source, _, _) = await SeedAsync();
        db.ProductVariants.Add(ProductVariant.Create(source.Id, "V-1"));
        await db.SaveChangesAsync();

        var parentPlan = await CatalogImportMatcher.BuildPlanAsync(
            ParsedCatalogPackage.Empty with { Products = [ProductRow(1, "A", "PARENT-A", CatalogImportOperation.Create)] },
            db,
            CatalogSkuStrategy.UseImportedSku,
            CancellationToken.None);
        var variantPlan = await PlanAsync(db, VariantRow(1, "V-1", "PARENT-A", CatalogImportOperation.Create));

        Assert.Equal(CatalogImportRowStatus.Invalid, parentPlan.Products.Single().Status);
        Assert.Contains("already exists", parentPlan.Products.Single().Errors.Single());
        Assert.Equal(CatalogImportRowStatus.Invalid, variantPlan.Variants.Single().Status);
        Assert.Contains("already exists", variantPlan.Variants.Single().Errors.Single());
    }

    [Fact]
    public async Task Matcher_DuplicateParentSkusAreInvalid()
    {
        var db = TestCatalogDbContextFactory.Create();
        var package = ParsedCatalogPackage.Empty with
        {
            Products = [ProductRow(1, "A", "PARENT-DUP"), ProductRow(2, "B", "PARENT-DUP")],
        };

        var plan = await CatalogImportMatcher.BuildPlanAsync(package, db, CatalogSkuStrategy.UseImportedSku, CancellationToken.None);

        Assert.Contains(plan.Products, p => p.Status == CatalogImportRowStatus.Invalid && p.Errors.Any(e => e.Contains("appears more than once")));
    }

    [Fact]
    public async Task Matcher_DuplicateVariantCombinationsAreInvalid()
    {
        var (db, _, _, _) = await SeedAsync();
        var package = ParsedCatalogPackage.Empty with
        {
            OptionGroups = [new ParsedOptionGroupRow("PARENT-A", "Size", "Size", null, 0, true)],
            Options = [new ParsedOptionRow("PARENT-A", "Size", "M", "M", 0)],
            Variants =
            [
                VariantRow(1, "V-A", "PARENT-A", pairs: [new("Size", "M")]),
                VariantRow(2, "V-B", "PARENT-A", pairs: [new("Size", "M")]),
            ],
        };

        var plan = await CatalogImportMatcher.BuildPlanAsync(package, db, CatalogSkuStrategy.UseImportedSku, CancellationToken.None);

        var duplicate = plan.Variants[1];
        Assert.Equal(CatalogImportRowStatus.Invalid, duplicate.Status);
        Assert.Contains(duplicate.Errors, e => e.Contains("Duplicate variant combination"));
    }

    [Fact]
    public async Task ToReport_CarriesMoveReplaceSkipCountsAndChanges()
    {
        var (db, a, _, c) = await SeedAsync();
        db.ProductVariants.AddRange(
            ProductVariant.Create(a.Id, "V-1"),
            ProductVariant.Create(c.Id, "V-2"),
            ProductVariant.Create(a.Id, "V-3"));
        await db.SaveChangesAsync();
        var plan = await CatalogImportMatcher.BuildPlanAsync(
            ParsedCatalogPackage.Empty with
            {
                Variants =
                [
                    VariantRow(1, "V-1", "PARENT-B", CatalogImportOperation.Move),
                    VariantRow(2, "V-2", "PARENT-C", CatalogImportOperation.Replace),
                    VariantRow(3, "V-3", "PARENT-A", CatalogImportOperation.Skip),
                ],
            },
            db,
            CatalogSkuStrategy.UseImportedSku,
            CancellationToken.None);

        var report = CatalogImportMatcher.ToReport(
            Guid.NewGuid(), CatalogPackageFormat.Xlsx, CatalogImportEntityType.Products, plan);

        Assert.Equal(1, report.MoveCount);
        Assert.Equal(1, report.ReplaceCount);
        Assert.Equal(1, report.SkipCount);
        var moveRow = Assert.Single(report.Rows.Where(r => r.EntityType == "Variant" && r.Status == CatalogImportRowStatus.Move));
        var change = Assert.Single(moveRow.Changes!.Where(ch => ch.Field == "ParentSku"));
        Assert.Equal("PARENT-A", change.Before);
        Assert.Equal("PARENT-B", change.After);
    }

    [Fact]
    public void Export_WritesStableParentSkuAndDedupesRepeatedOptionLabelsInVariantNames()
    {
        var package = ParsedCatalogPackage.Empty with
        {
            Products =
            [
                new ParsedProductRow(1, "PARENT-STABLE", "Game Pass", null, null, null, 0m, "games", "Draft", 0, [], [], ParentSku: "PARENT-STABLE"),
            ],
            OptionGroups =
            [
                new ParsedOptionGroupRow("PARENT-STABLE", "Duration", "Duration", null, 0, true),
                new ParsedOptionGroupRow("PARENT-STABLE", "Region", "Region", null, 1, true),
                new ParsedOptionGroupRow("PARENT-STABLE", "Edition", "Edition", null, 2, true),
            ],
            Options =
            [
                new ParsedOptionRow("PARENT-STABLE", "Duration", "1 Month", "1 Month", 0),
                new ParsedOptionRow("PARENT-STABLE", "Region", "US", "US", 0),
                new ParsedOptionRow("PARENT-STABLE", "Edition", "US", "US", 0),
            ],
            Variants =
            [
                new ParsedVariantRow(
                    1, "GP-1", "PARENT-STABLE", null, null, "Draft", 5, null, [], null,
                    CatalogImportOperation.Auto, false, null,
                    [new("Duration", "1 Month"), new("Region", "US"), new("Edition", "US")], null),
            ],
        };

        var file = ExportCatalogJobHandler.BuildCatalogXlsx(package);
        using var workbook = new XLWorkbook(new MemoryStream(file));
        var sheet = workbook.Worksheet("Products");

        Assert.Equal("PARENT-STABLE", sheet.Cell(2, 1).GetString());
        Assert.Equal("PARENT-STABLE", sheet.Cell(2, 6).GetString());
        Assert.Equal("Parent", sheet.Cell(2, 5).GetString());
        Assert.Equal("Game Pass - 1 Month - US", sheet.Cell(3, 2).GetString());
        Assert.Equal("Duration=1 Month; Region=US; Edition=US", sheet.Cell(3, 16).GetString());
    }
}
