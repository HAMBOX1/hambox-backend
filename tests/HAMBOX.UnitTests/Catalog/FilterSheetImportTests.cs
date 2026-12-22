using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.Filters;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Catalog.Infrastructure.Packaging;
using HAMBOX.UnitTests.Catalog.Inventory.VariantLifecycle;
using HAMBOX.UnitTests.Commerce.TestDoubles;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.UnitTests.Catalog;

/// <summary>Bulk filter management from Excel / CSV sheets: validation first, data protection, and undo.</summary>
public sealed class FilterSheetImportTests
{
    private static async Task<(TestCatalogDbContext Db, List<Product> Products)> SeedAsync(int count = 3)
    {
        var db = TestCatalogDbContextFactory.Create();
        var category = Category.Create("أ", "Xbox Games", $"xbox-{Guid.NewGuid():N}");
        db.Categories.Add(category);
        var products = Enumerable.Range(1, count)
            .Select(i => Product.Create($"منتج {i}", $"Product {i}", "d", "d", 10m * i, category.Id))
            .ToList();
        db.Products.AddRange(products);
        for (var i = 0; i < products.Count; i++)
        {
            var variant = ProductVariant.Create(products[i].Id, $"SKU-{i + 1}");
            variant.Activate();
            db.ProductVariants.Add(variant);
        }

        await db.SaveChangesAsync();
        var save = new SaveFilterDefinitionCommandHandler(db, new FakeCurrentUserService("admin-1", "Admin"));
        await save.Handle(new SaveFilterDefinitionCommand(null, new SaveFilterDefinitionInput(
            "Game Mode", null, true, true, false, true, null,
            [new FilterValueDto(null, "", "Single Player", null, 0, true), new FilterValueDto(null, "", "Multiplayer", null, 1, true)])), CancellationToken.None);
        await save.Handle(new SaveFilterDefinitionCommand(null, new SaveFilterDefinitionInput(
            "Region", null, false, true, false, true, null,
            [new FilterValueDto(null, "", "Global", null, 0, true), new FilterValueDto(null, "", "US", null, 1, true)])), CancellationToken.None);
        return (db, products);
    }

    private static FilterSheet Sheet(string[] header, params string[][] rows) => new(header, rows.Select(r => (IReadOnlyList<string>)r).ToList());

    private static Task<HAMBOX.SharedKernel.Results.Result<FilterImportPreviewDto>> RunAsync(
        TestCatalogDbContext db, FilterSheet sheet, FilterAssignMode mode = FilterAssignMode.Merge, bool apply = false, bool allowNew = false, string hash = "h1") =>
        new ImportProductFiltersCommandHandler(db, new FakeCurrentUserService("admin-1", "Admin"))
            .Handle(new ImportProductFiltersCommand(sheet, "sheet.xlsx", hash, mode, allowNew, apply), CancellationToken.None);

    [Fact]
    public async Task SeveralSkusOfOneProduct_AddUpTheirValues_AndCommasSeparateThem()
    {
        var (db, products) = await SeedAsync(1);
        var variant = ProductVariant.Create(products[0].Id, "SKU-1B");
        variant.Activate();
        db.ProductVariants.Add(variant);
        await db.SaveChangesAsync();
        // The client's layout: the parent row carries the genres, a variant row carries its region.
        var sheet = Sheet(
            ["SKU", "ProductName", "Game Mode", "Region"],
            ["SKU-1", "Product 1", "Single Player, Multiplayer", ""],
            ["SKU-1B", "Product 1 US", "", "US"]);

        var result = (await RunAsync(db, sheet, apply: true)).Value;

        Assert.Empty(result.Errors);
        Assert.Empty(result.Warnings);
        Assert.True(result.Applied);
        Assert.Equal(1, result.ProductsToChange);
        Assert.Equal(3, await db.ProductFilterValues.CountAsync());
    }

    [Fact]
    public async Task APreviewChangesNothing_AndShowsOldAndNewValues()
    {
        var (db, products) = await SeedAsync();
        var sheet = Sheet(["ProductId", "game-mode"], [products[0].Id.ToString(), "Single Player|Multiplayer"]);

        var preview = (await RunAsync(db, sheet)).Value;

        Assert.Empty(preview.Errors);
        Assert.Equal(1, preview.ProductsToChange);
        Assert.Equal(2, preview.ValuesToAdd);
        Assert.False(preview.Applied);
        Assert.Equal("Single Player | Multiplayer".Split(" | ").Order(), preview.Changes[0].NewValues.Split(" | ").Order());
        Assert.Equal(0, await db.ProductFilterValues.CountAsync());
    }

    [Fact]
    public async Task ApplyingTagsProductsByIdOrSku_AndLeavesEverythingElseAlone()
    {
        var (db, products) = await SeedAsync();
        var priceBefore = products.Select(p => p.Price).ToList();
        var sheet = Sheet(
            ["ProductId", "SKU", "Region", "Game Mode"],
            [products[0].Id.ToString(), "", "US", "Multiplayer"],
            ["", "sku-2", "Global", ""]);

        var result = (await RunAsync(db, sheet, apply: true)).Value;

        Assert.True(result.Applied);
        Assert.Equal(2, result.ProductsToChange);
        Assert.Equal(3, await db.ProductFilterValues.CountAsync());
        Assert.Equal(priceBefore, (await db.Products.OrderBy(p => p.NameEn).ToListAsync()).Select(p => p.Price).ToList());
    }

    [Fact]
    public async Task ModesMergeReplaceAndRemoveBehaveAsNamed_AndColumnsNotInTheSheetStayUntouched()
    {
        var (db, products) = await SeedAsync(1);
        var id = products[0].Id.ToString();
        await RunAsync(db, Sheet(["ProductId", "Game Mode", "Region"], [id, "Single Player", "US"]), apply: true, hash: "a");

        await RunAsync(db, Sheet(["ProductId", "Game Mode"], [id, "Multiplayer"]), FilterAssignMode.Merge, apply: true, hash: "b");
        Assert.Equal(3, await db.ProductFilterValues.CountAsync());

        await RunAsync(db, Sheet(["ProductId", "Game Mode"], [id, "Multiplayer"]), FilterAssignMode.Replace, apply: true, hash: "c");
        Assert.Equal(2, await db.ProductFilterValues.CountAsync());

        await RunAsync(db, Sheet(["ProductId", "Game Mode"], [id, "Multiplayer"]), FilterAssignMode.Remove, apply: true, hash: "d");
        // Region was never in those sheets, so its tag is still there.
        var left = await db.ProductFilterValues.Join(db.FilterValues, t => t.FilterValueId, v => v.Id, (t, v) => v.Value).ToListAsync();
        Assert.Equal(["us"], left);
    }

    [Fact]
    public async Task UnknownProductsValuesAndRepeatedRowsAreReported_AndNothingIsApplied()
    {
        var (db, products) = await SeedAsync(1);
        var id = products[0].Id.ToString();
        var sheet = Sheet(
            ["ProductId", "Game Mode"],
            [Guid.NewGuid().ToString(), "Single Player"],
            [id, "Co-op"],
            [id, "Single Player"]);

        var result = (await RunAsync(db, sheet, apply: true)).Value;

        Assert.False(result.Applied);
        Assert.Equal(3, result.Errors.Count);
        Assert.Contains(result.Errors, e => e.Row == 2 && e.Message.Contains("No product"));
        Assert.Contains(result.Errors, e => e.Row == 3 && e.Message.Contains("Co-op"));
        Assert.Contains(result.Errors, e => e.Row == 4 && e.Message.Contains("more than once"));
        Assert.Equal(0, await db.ProductFilterValues.CountAsync());
    }

    [Fact]
    public async Task NewValuesNeedExplicitPermission_AndAreCreatedOnlyWhenAllowed()
    {
        var (db, products) = await SeedAsync(1);
        var sheet = Sheet(["ProductId", "Game Mode"], [products[0].Id.ToString(), "Co-op"]);

        var refused = (await RunAsync(db, sheet, apply: true)).Value;
        Assert.NotEmpty(refused.Errors);

        var allowed = (await RunAsync(db, sheet, apply: true, allowNew: true, hash: "new")).Value;
        Assert.True(allowed.Applied);
        Assert.Equal(["Game Mode: Co-op"], allowed.NewValues);
        Assert.Contains(await db.FilterValues.ToListAsync(), v => v.Value == "co-op");
    }

    [Fact]
    public async Task ASingleChoiceFilterRefusesSeveralValues()
    {
        var (db, products) = await SeedAsync(1);

        var result = (await RunAsync(db, Sheet(["ProductId", "Region"], [products[0].Id.ToString(), "Global|US"]))).Value;

        Assert.Contains(result.Errors, e => e.Message.Contains("allows one value"));
    }

    [Fact]
    public async Task TheSameFileCannotBeAppliedTwice_AndAnImportCanBeUndone()
    {
        var (db, products) = await SeedAsync(1);
        var sheet = Sheet(["ProductId", "Game Mode"], [products[0].Id.ToString(), "Single Player"]);

        var first = (await RunAsync(db, sheet, apply: true, hash: "same")).Value;
        var second = (await RunAsync(db, sheet, apply: true, hash: "same")).Value;
        Assert.True(first.Applied);
        Assert.False(second.Applied);
        Assert.Contains(second.Errors, e => e.Message.Contains("already applied"));

        var undo = await new UndoFilterImportCommandHandler(db).Handle(new UndoFilterImportCommand(first.LogId!.Value), CancellationToken.None);
        Assert.True(undo.IsSuccess);
        Assert.Equal(0, await db.ProductFilterValues.CountAsync());

        var again = (await RunAsync(db, sheet, apply: true, hash: "same")).Value;
        Assert.True(again.Applied);
    }

    [Fact]
    public async Task ADefinitionsSheetCreatesAndUpdatesButNeverDeletes()
    {
        var (db, _) = await SeedAsync(0);
        var sheet = Sheet(
            ["FilterKey", "FilterName", "MultiSelect", "ValueLabel"],
            ["game-mode", "Game Mode", "yes", "Co-op"],
            ["offers", "Offers", "yes", "Flash Sale"],
            ["offers", "Offers", "yes", "Black Friday"]);

        var result = await new ImportFilterDefinitionsCommandHandler(db, new FakeCurrentUserService("admin-1", "Admin"))
            .Handle(new ImportFilterDefinitionsCommand(sheet, "defs.csv", "defs", true), CancellationToken.None);

        Assert.True(result.Value.Applied);
        Assert.Equal(3, await db.FilterValues.CountAsync(v => v.Value == "co-op" || v.Value == "flash-sale" || v.Value == "black-friday"));
        // The two values game-mode already had are still there.
        Assert.Equal(3, await db.FilterValues.CountAsync(v => v.Value == "single-player" || v.Value == "multiplayer" || v.Value == "co-op"));
        Assert.Equal(3, await db.FilterDefinitions.CountAsync());
    }

    [Fact]
    public async Task TheExportListsProductsWithTheirValues_AndTheTemplateIsEmpty()
    {
        var (db, products) = await SeedAsync(2);
        await RunAsync(db, Sheet(["ProductId", "Game Mode"], [products[0].Id.ToString(), "Single Player|Multiplayer"]), apply: true);

        var sheet = (await new ExportProductFiltersQueryHandler(db).Handle(new ExportProductFiltersQuery(null, null, false), CancellationToken.None)).Value;
        var template = (await new ExportProductFiltersQueryHandler(db).Handle(new ExportProductFiltersQuery(null, null, true), CancellationToken.None)).Value;

        Assert.Equal(["RecordType", "ProductId", "VariantId", "SKU", "Name", "Category", "game-mode", "region"], sheet.Header);
        Assert.Equal(4, sheet.Rows.Count); // each product, then its variant
        var tagged = sheet.Rows.Single(r => r[0] == "Product" && r[1] == products[0].Id.ToString());
        Assert.Equal("multiplayer|single-player", tagged[6]);
        Assert.Equal("", tagged[3]); // a product without a SKU of its own does not borrow its variant's
        Assert.Empty(template.Rows);
    }

    [Fact]
    public void CsvParsingHandlesQuotesAndSemicolons()
    {
        var records = FilterSheetCodec.ParseCsv("ProductId,Name\r\n1,\"Halo, \"\"Infinite\"\"\"\r\n2,Forza\r\n");

        Assert.Equal(3, records.Count);
        Assert.Equal("Halo, \"Infinite\"", records[1][1]);
        Assert.Equal(["a", "b"], FilterSheetCodec.ParseCsv("a;b\n")[0]);
    }

    // ---------- variants' own values ----------

    private static async Task<ProductVariant> AddVariantAsync(TestCatalogDbContext db, Product product, string sku)
    {
        var variant = ProductVariant.Create(product.Id, sku);
        db.ProductVariants.Add(variant);
        await db.SaveChangesAsync();
        return variant;
    }

    /// <summary>What a variant answers itself: null when it follows its product.</summary>
    private static async Task<string?> OwnAsync(TestCatalogDbContext db, string sku, string filter)
    {
        db.ChangeTracker.Clear();
        var id = await db.ProductVariants.Where(v => v.Sku == sku).Select(v => v.Id).SingleAsync();
        var filterId = await db.FilterDefinitions.Where(d => d.Key == filter).Select(d => d.Id).SingleAsync();
        if (!await db.VariantFilters.AnyAsync(f => f.VariantId == id && f.FilterId == filterId))
        {
            return null;
        }

        var values = await db.VariantFilterValues.Where(v => v.VariantId == id && v.FilterId == filterId)
            .Join(db.FilterValues, t => t.FilterValueId, v => v.Id, (t, v) => v.Value).ToListAsync();
        return string.Join("|", values.Order());
    }

    private static async Task<string> ProductAsync(TestCatalogDbContext db, Product product, string filter)
    {
        var filterId = await db.FilterDefinitions.Where(d => d.Key == filter).Select(d => d.Id).SingleAsync();
        return string.Join("|", (await db.ProductFilterValues.Where(t => t.ProductId == product.Id && t.FilterId == filterId)
            .Join(db.FilterValues, t => t.FilterValueId, v => v.Id, (t, v) => v.Value).ToListAsync()).Order());
    }

    [Fact]
    public async Task AVariantRow_ChangesOnlyThatVariant_AndAProductRowOnlyTheProduct()
    {
        var (db, products) = await SeedAsync(1);
        await AddVariantAsync(db, products[0], "SKU-1B");
        var sheet = Sheet(
            ["RecordType", "ProductId", "SKU", "Region", "Game Mode"],
            ["Product", products[0].Id.ToString(), "", "Global", "Multiplayer"],
            ["Variant", products[0].Id.ToString(), "SKU-1", "US", ""],
            ["Variant", "", "SKU-1B", "", "(none)"]);

        var result = (await RunAsync(db, sheet, apply: true)).Value;

        Assert.Empty(result.Errors);
        Assert.Equal((1, 2), (result.ProductsToChange, result.VariantsToChange));
        Assert.Equal(("global", "multiplayer"), (await ProductAsync(db, products[0], "region"), await ProductAsync(db, products[0], "game-mode")));
        Assert.Equal(("us", null), (await OwnAsync(db, "SKU-1", "region"), await OwnAsync(db, "SKU-1", "game-mode")));
        Assert.Equal((null, ""), (await OwnAsync(db, "SKU-1B", "region"), await OwnAsync(db, "SKU-1B", "game-mode")));
        var own = result.Changes.Single(c => c.Sku == "SKU-1");
        Assert.Equal((true, false, "Global", "US"), (own.OldFollows, own.NewFollows, own.OldValues, own.NewValues));
    }

    [Theory]
    [InlineData(FilterAssignMode.Merge)]
    [InlineData(FilterAssignMode.Replace)]
    public async Task TheExportOfProductsAndVariants_ComesBackUnchanged(FilterAssignMode mode)
    {
        var (db, products) = await SeedAsync(2);
        await AddVariantAsync(db, products[0], "SKU-1B");
        await RunAsync(db, Sheet(
            ["RecordType", "ProductId", "SKU", "Region", "Game Mode"],
            ["Product", products[0].Id.ToString(), "", "Global", "Single Player|Multiplayer"],
            ["Variant", "", "SKU-1", "US", "(none)"]), apply: true);
        var sheet = (await new ExportProductFiltersQueryHandler(db).Handle(new ExportProductFiltersQuery(null, null, false), CancellationToken.None)).Value;
        var row = sheet.Rows.Single(r => r[3] == "SKU-1");
        Assert.Equal(("Variant", "(none)", "us"), (row[0], row[6], row[7]));
        Assert.Equal(("", ""), (sheet.Rows.Single(r => r[3] == "SKU-1B")[6], sheet.Rows.Single(r => r[3] == "SKU-1B")[7]));

        var result = (await RunAsync(db, sheet, mode, apply: true, hash: "again")).Value;

        Assert.Empty(result.Errors);
        Assert.Empty(result.Changes);
        Assert.Equal((0, 0, 5), (result.ProductsToChange, result.VariantsToChange, result.UnchangedRows));
    }

    [Fact]
    public async Task ReplaceWithABlankVariantCell_LeavesTheVariantAlone_AndInheritMakesItFollowAgain()
    {
        var (db, products) = await SeedAsync(1);
        await RunAsync(db, Sheet(["RecordType", "SKU", "Region"], ["Variant", "SKU-1", "US"]), apply: true, hash: "a");

        await RunAsync(db, Sheet(["RecordType", "SKU", "Region", "Game Mode"], ["Variant", "SKU-1", "", ""]), FilterAssignMode.Replace, apply: true, hash: "b");
        Assert.Equal(("us", null), (await OwnAsync(db, "SKU-1", "region"), await OwnAsync(db, "SKU-1", "game-mode")));

        await RunAsync(db, Sheet(["RecordType", "SKU", "Region"], ["Variant", "SKU-1", "(inherit)"]), apply: true, hash: "c");
        Assert.Null(await OwnAsync(db, "SKU-1", "region"));
    }

    [Fact]
    public async Task AddingToAFollowingVariant_StartsFromTheProductsValuesInTheSameFile_AndRemovingToo()
    {
        var (db, products) = await SeedAsync(1);
        await AddVariantAsync(db, products[0], "SKU-1B");
        await RunAsync(db, Sheet(
            ["RecordType", "ProductId", "SKU", "Game Mode"],
            ["Variant", "", "SKU-1", "Multiplayer"],
            ["Product", products[0].Id.ToString(), "", "Single Player"]), apply: true, hash: "a");
        Assert.Equal("multiplayer|single-player", await OwnAsync(db, "SKU-1", "game-mode"));

        await RunAsync(db, Sheet(["RecordType", "SKU", "Game Mode"], ["Variant", "SKU-1B", "Single Player"]), FilterAssignMode.Remove, apply: true, hash: "b");
        Assert.Equal("", await OwnAsync(db, "SKU-1B", "game-mode"));
        Assert.Equal("single-player", await ProductAsync(db, products[0], "game-mode"));
    }

    [Fact]
    public async Task AddingToAFilterThatTakesOneValue_SwapsIt()
    {
        var (db, products) = await SeedAsync(1);
        await RunAsync(db, Sheet(["ProductId", "Region"], [products[0].Id.ToString(), "US"]), apply: true, hash: "a");

        await RunAsync(db, Sheet(["ProductId", "Region"], [products[0].Id.ToString(), "Global"]), apply: true, hash: "b");

        Assert.Equal("global", await ProductAsync(db, products[0], "region"));
    }

    [Fact]
    public async Task RowsThatNameTheWrongRecord_AreRefused()
    {
        var (db, products) = await SeedAsync(2);
        var sheet = Sheet(
            ["RecordType", "ProductId", "VariantId", "SKU", "Region"],
            ["Variant", products[1].Id.ToString(), "", "SKU-1", "US"],
            ["Product", "", "", "SKU-1", "US"],
            ["Variant", products[0].Id.ToString(), "", "", "US"],
            ["Bundle", products[0].Id.ToString(), "", "", "US"],
            ["Product", products[0].Id.ToString(), "", "", "(inherit)"],
            ["Variant", "", Guid.NewGuid().ToString(), "", "US"],
            ["Variant", "", "", "SKU-2", "US"],
            ["Variant", "", "", "sku-2", "Global"]);

        var result = (await RunAsync(db, sheet, apply: true)).Value;

        Assert.False(result.Applied);
        Assert.Equal([2, 3, 4, 5, 6, 7, 9], result.Errors.Select(e => e.Row));
        Assert.Contains("another product", result.Errors[0].Message);
        Assert.Contains("RecordType", result.Errors[1].Message);
        Assert.Contains("(inherit)", result.Errors[4].Message);
        Assert.Contains("more than once", result.Errors[6].Message);
    }

    // ---------- which value a cell means ----------

    [Fact]
    public async Task AValueIsFoundByItsOwnText_NeverByOneThatOnlyLooksLikeIt()
    {
        var (db, products) = await SeedAsync(1);
        var save = new SaveFilterDefinitionCommandHandler(db, new FakeCurrentUserService("admin-1", "Admin"));
        await save.Handle(new SaveFilterDefinitionCommand(null, new SaveFilterDefinitionInput(
            "Players", null, true, true, false, true, null,
            [new FilterValueDto(null, "15", "15", null, 0, true), new FilterValueDto(null, "1-5", "1-5", null, 1, true), new FilterValueDto(null, "eur10", "\u20ac10", null, 2, true),
             new FilterValueDto(null, "all-ages", "All, any age", null, 3, true)])), CancellationToken.None);
        var id = products[0].Id.ToString();

        await RunAsync(db, Sheet(["ProductId", "Players"], [id, "1-5"]), apply: true, hash: "a");
        Assert.Equal("1-5", await ProductAsync(db, products[0], "players"));

        await RunAsync(db, Sheet(["ProductId", "Players"], [id, "All, any age"]), FilterAssignMode.Replace, apply: true, hash: "b");
        Assert.Equal("all-ages", await ProductAsync(db, products[0], "players"));

        var dollars = (await RunAsync(db, Sheet(["ProductId", "Players"], [id, "$10"]))).Value;
        Assert.Contains(dollars.Errors, e => e.Message.Contains("$10"));
    }

    [Fact]
    public async Task TwoFiltersWithOneName_AreToldApartByTheirKeys()
    {
        var (db, products) = await SeedAsync(1);
        var save = new SaveFilterDefinitionCommandHandler(db, new FakeCurrentUserService("admin-1", "Admin"));
        for (var i = 0; i < 2; i++)
        {
            await save.Handle(new SaveFilterDefinitionCommand(null, new SaveFilterDefinitionInput(
                "Genre", null, true, true, false, true, null, [new FilterValueDto(null, "", "RPG", null, 0, true)], i == 0 ? null : "genre-2")), CancellationToken.None);
        }

        var keys = await db.FilterDefinitions.Where(d => d.NameEn == "Genre").Select(d => d.Key).OrderBy(k => k.Length).ToListAsync();
        Assert.Equal(2, keys.Count);
        var id = products[0].Id.ToString();

        await RunAsync(db, Sheet(["ProductId", keys[1]], [id, "RPG"]), apply: true);
        Assert.Equal(("", "rpg"), (await ProductAsync(db, products[0], keys[0]), await ProductAsync(db, products[0], keys[1])));
        Assert.Contains((await RunAsync(db, Sheet(["ProductId", "GENRE "], [id, "RPG"]), hash: "x")).Value.Errors, e => e.Message.Contains(keys[1]));
    }

    [Fact]
    public async Task ANewValue_KeepsTheTextAsItsLabel()
    {
        var (db, products) = await SeedAsync(1);

        await RunAsync(db, Sheet(["RecordType", "SKU", "Game Mode"], ["Variant", "SKU-1", "Co-Op (local)"]), apply: true, allowNew: true);

        Assert.Contains(await db.FilterValues.ToListAsync(), v => v is { Value: "co-op-local", LabelEn: "Co-Op (local)" });
        Assert.Equal("co-op-local", await OwnAsync(db, "SKU-1", "game-mode"));
    }

    [Fact]
    public async Task UndoingAnImport_PutsVariantsBack_ButKeepsWhatWasEditedSince()
    {
        var (db, products) = await SeedAsync(2);
        await RunAsync(db, Sheet(["RecordType", "SKU", "Region"], ["Variant", "SKU-2", "Global"]), apply: true, hash: "before");
        var log = (await RunAsync(db, Sheet(
            ["RecordType", "ProductId", "SKU", "Region", "Game Mode"],
            ["Product", products[0].Id.ToString(), "", "US", ""],
            ["Variant", "", "SKU-1", "", "Co-op"],
            ["Variant", "", "SKU-2", "US", ""]), apply: true, allowNew: true, hash: "import")).Value.LogId!.Value;
        await RunAsync(db, Sheet(["RecordType", "SKU", "Region"], ["Variant", "SKU-2", "(none)"]), apply: true, hash: "after");
        db.ChangeTracker.Clear();

        Assert.True((await new UndoFilterImportCommandHandler(db).Handle(new UndoFilterImportCommand(log), CancellationToken.None)).IsSuccess);

        Assert.Equal("", await ProductAsync(db, products[0], "region"));
        Assert.Null(await OwnAsync(db, "SKU-1", "game-mode"));
        Assert.Equal("", await OwnAsync(db, "SKU-2", "region")); // changed after the import
        Assert.DoesNotContain(await db.FilterValues.ToListAsync(), v => v.Value == "co-op");
    }

    [Fact]
    public async Task ACatalogThatChangedSinceThePreview_IsNotTouched()
    {
        var (db, products) = await SeedAsync(1);
        var id = products[0].Id.ToString();
        var sheet = Sheet(["ProductId", "Game Mode"], [id, "Single Player"]);
        var preview = (await RunAsync(db, sheet, FilterAssignMode.Replace)).Value;
        await RunAsync(db, Sheet(["ProductId", "Game Mode"], [id, "Multiplayer"]), apply: true, hash: "other");

        var result = (await new ImportProductFiltersCommandHandler(db, new FakeCurrentUserService("admin-1", "Admin")).Handle(
            new ImportProductFiltersCommand(sheet, "s.xlsx", "h", FilterAssignMode.Replace, false, true, preview.Fingerprint), CancellationToken.None)).Value;

        Assert.False(result.Applied);
        Assert.Contains(result.Errors, e => e.Message.Contains("changed"));
        Assert.Equal("multiplayer", await ProductAsync(db, products[0], "game-mode"));
    }

    // ---------- the filter library ----------

    private static async Task<FilterImportPreviewDto> LibraryAsync(TestCatalogDbContext db, FilterSheet sheet, bool apply = true) =>
        (await new ImportFilterDefinitionsCommandHandler(db, new FakeCurrentUserService("admin-1", "Admin"))
            .Handle(new ImportFilterDefinitionsCommand(sheet, "defs.csv", Guid.NewGuid().ToString("N"), apply), CancellationToken.None)).Value;

    private static async Task<string> LibraryTextAsync(TestCatalogDbContext db)
    {
        db.ChangeTracker.Clear();
        return string.Join("\n", (await db.FilterDefinitions.Include(d => d.Values).OrderBy(d => d.Key).ToListAsync()).Select(d =>
            $"{d.Id}|{d.Key}|{d.NameEn}|{d.NameAr}|{d.IsMultiSelect}|{d.IsActive}|{d.ShowWhenEmpty}|{d.DefaultExpanded}|{d.SortOrder}|{d.ScopeCategoryIds}|{d.ModifiedOnUtc:O}|"
            + string.Join(",", d.Values.OrderBy(v => v.Value).Select(v => $"{v.Id}/{v.Value}/{v.LabelEn}/{v.LabelAr}/{v.SortOrder}/{v.IsActive}"))));
    }

    [Fact]
    public async Task TheLibraryExport_IsComplete_AndComesBackUnchanged()
    {
        var (db, products) = await SeedAsync(1);
        var category = await db.Categories.SingleAsync();
        var region = await db.FilterDefinitions.SingleAsync(d => d.Key == "region");
        region.Update("Region", "\u0627\u0644\u0645\u0646\u0637\u0642\u0629", false, false, true, false, [category.Id]);
        region.SetSortOrder(7);
        await db.SaveChangesAsync();
        var before = await LibraryTextAsync(db);

        var sheet = (await new ExportFilterDefinitionsQueryHandler(db).Handle(new ExportFilterDefinitionsQuery(), CancellationToken.None)).Value;
        var row = sheet.Rows.First(r => r[0] == "region").Zip(sheet.Header, (v, h) => (h, v)).ToDictionary(x => x.h, x => x.v);
        Assert.Equal(("no", "no", "yes", "no", "7", category.Slug), (row["MultiSelect"], row["Active"], row["ShowWhenEmpty"], row["DefaultExpanded"], row["FilterSort"], row["OnlyInCategories"]));
        var result = await LibraryAsync(db, sheet);

        Assert.Empty(result.Errors);
        Assert.Empty(result.Changes);
        Assert.Equal((0, 0), (result.FiltersToCreate, result.FiltersToUpdate));
        Assert.Equal(before, await LibraryTextAsync(db));
    }

    [Fact]
    public async Task ALibraryRow_ShowsAndChangesOnlyTheCellsThatDiffer()
    {
        var (db, _) = await SeedAsync(0);
        var sheet = Sheet(
            ["FilterKey", "FilterName", "Active", "ValueKey", "ValueLabel", "ValueSort", "ValueActive"],
            ["game-mode", "Game Mode", "yes", "single-player", "Solo", "", ""],
            ["game-mode", "Play Mode", "", "multiplayer", "", "9", "no"]);

        var result = await LibraryAsync(db, sheet);

        Assert.Empty(result.Errors);
        Assert.Equal((0, 1), (result.FiltersToCreate, result.FiltersToUpdate));
        Assert.Equal(
            ["game-mode FilterName: Game Mode > Play Mode", "game-mode single-player ValueLabel: Single Player > Solo", "game-mode multiplayer ValueSort: 1 > 9", "game-mode multiplayer ValueActive: yes > no"],
            result.Changes.Select(c => $"{c.FilterKey} {(c.ValueKey is null ? "" : c.ValueKey + " ")}{c.Field}: {c.OldValues} > {c.NewValues}"));
        var saved = await db.FilterDefinitions.Include(d => d.Values).SingleAsync(d => d.Key == "game-mode");
        Assert.True(saved is { NameEn: "Play Mode", IsActive: true });
        Assert.Contains(saved.Values, v => v is { Value: "multiplayer", LabelEn: "Multiplayer", SortOrder: 9, IsActive: false });
    }

    [Fact]
    public async Task BadLibraryCells_AreRefused_AndNothingIsSaved()
    {
        var (db, _) = await SeedAsync(0);
        var before = await LibraryTextAsync(db);
        var sheet = Sheet(
            ["FilterKey", "FilterName", "Active", "ValueKey", "ValueLabel", "ValueSort", "OnlyInCategories"],
            ["game-mode", "", "maybe", "", "", "", ""],
            ["region", "Area", "", "us", "", "first", ""],
            ["region", "Zone", "", "us", "", "", ""],
            ["offers", "Offers", "", "sale", "Sale", "", "no-such-category"],
            ["offers", "", "", "new-one", "", "", ""]);

        var result = await LibraryAsync(db, sheet);

        Assert.False(result.Applied);
        foreach (var expected in new[] { "Active", "ValueSort", "more than once", "FilterName", "no-such-category", "ValueLabel" })
        {
            Assert.Contains(result.Errors, e => e.Message.Contains(expected));
        }

        Assert.Equal(before, await LibraryTextAsync(db));
    }

    [Fact]
    public void ASheetTooLongToRead_IsRefused_NeverCutShort()
    {
        var csv = "SKU,Region\n" + string.Concat(Enumerable.Range(0, 50_001).Select(i => $"S{i},US\n"));

        Assert.Throws<InvalidDataException>(() => new FilterSheetCodec().Read(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(csv)), "a.csv"));
    }

    [Fact]
    public void ACsvOfOurs_ReadsBackAsItWasWritten()
    {
        var codec = new FilterSheetCodec();
        var sheet = Sheet(["ValueKey", "ValueLabel"], ["18", "+18"], ["at", "@home, \"=x\""], ["q", "'quoted"]);

        var back = codec.Read(new MemoryStream(codec.Write(sheet, "csv")), "a.csv");

        Assert.Equal(sheet.Rows, back.Rows);
    }

    [Fact]
    public async Task ASharedValue_CreatedByAnImport_SurvivesItsUndo_WhenSomethingElseUsesIt()
    {
        var (db, products) = await SeedAsync(2);
        var log = (await RunAsync(db, Sheet(["ProductId", "Game Mode"], [products[0].Id.ToString(), "Co-op"]), apply: true, allowNew: true, hash: "a")).Value.LogId!.Value;
        await RunAsync(db, Sheet(["RecordType", "SKU", "Game Mode"], ["Variant", "SKU-2", "Co-op"]), apply: true, hash: "b");
        db.ChangeTracker.Clear();

        await new UndoFilterImportCommandHandler(db).Handle(new UndoFilterImportCommand(log), CancellationToken.None);

        Assert.Equal("", await ProductAsync(db, products[0], "game-mode"));
        Assert.Equal("co-op", await OwnAsync(db, "SKU-2", "game-mode"));
    }

    [Fact]
    public async Task UndoingASwap_DoesNotStackTheOldValueOnALaterOne()
    {
        var (db, products) = await SeedAsync(1);
        var id = products[0].Id.ToString();
        await RunAsync(db, Sheet(["ProductId", "Region"], [id, "US"]), apply: true, hash: "a");
        var log = (await RunAsync(db, Sheet(["ProductId", "Region"], [id, "Global"]), apply: true, hash: "b")).Value.LogId!.Value;
        await RunAsync(db, Sheet(["ProductId", "Region"], [id, "EU"]), apply: true, allowNew: true, hash: "c");
        db.ChangeTracker.Clear();

        await new UndoFilterImportCommandHandler(db).Handle(new UndoFilterImportCommand(log), CancellationToken.None);

        Assert.Equal("eu", await ProductAsync(db, products[0], "region"));
    }
}
