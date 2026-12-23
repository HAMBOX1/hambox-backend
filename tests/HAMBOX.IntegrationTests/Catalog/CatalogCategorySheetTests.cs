using ClosedXML.Excel;
using HAMBOX.Modules.Catalog.Application.Features.Categories.GetCategoryTree;
using HAMBOX.Modules.Catalog.Application.Features.ImportExport;
using HAMBOX.Modules.Catalog.Application.Features.Products;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Collections;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Catalog.Infrastructure.Packaging;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.IntegrationTests.Catalog;

/// <summary>The Categories and Internal Categories sheets: what they export comes back unchanged, and an edit changes only what it names.</summary>
public sealed class CatalogCategorySheetTests(CatalogImportHarness harness) : IClassFixture<CatalogImportHarness>
{
    private const string Html = "<p>Rich &amp; <strong>bold</strong></p><ul><li>one</li></ul>";

    private static Dictionary<string, string> Row(params (string Header, string Value)[] cells) => cells.ToDictionary(c => c.Header, c => c.Value);

    private sealed record Seeded(string Tag, Guid Root, Guid Child, Guid Leaf, string RootSlug, string ChildSlug, string LeafSlug, string[] Keys);

    /// <summary>
    /// Root → Child → Leaf. The root's filter list has names, a condition, a hidden entry and an order of its own; the child's adds
    /// one filter and drops another; the leaf inherits.
    /// </summary>
    private async Task<Seeded> SeedAsync()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        string[] keys = [$"platform{tag}", $"region{tag}", $"genre{tag}", $"mode{tag}"];
        await using var db = harness.NewContext();
        var root = Category.Create("جذر", $"Root {tag}", $"root-{tag}");
        root.SetDescription(Html);
        root.SetDescriptionAr("وصف");
        root.SetSortOrder(999);
        root.SetImage($"/uploads/{tag}.png", $"uploads/{tag}.png");
        root.SetEffectiveImageUrl($"/uploads/{tag}.png");
        var child = Category.Create("ابن", $"Child {tag}", $"child-{tag}", root.Id);
        child.SetEffectiveImageUrl($"/uploads/{tag}.png");
        child.SetDraft(true);
        var leaf = Category.Create("ورقة", $"Leaf {tag}", $"leaf-{tag}", child.Id);
        leaf.SetSortOrder(3);
        leaf.Deactivate();
        db.AddRange(root, child, leaf);
        db.AddRange(keys.Select(k => FilterDefinition.Create(k, k, null)));
        db.AddRange(
            CategoryFacetSetting.Create(root.Id, keys[2], "Genre!", "النوع", 0, true, keys[0], ["xbox"]),
            CategoryFacetSetting.Create(root.Id, keys[0], null, null, 1, true),
            CategoryFacetSetting.Create(root.Id, keys[1], "Hidden one", null, 2, false),
            CategoryFacetSetting.Create(child.Id, keys[3], "Mode", null, 0, true),
            CategoryFacetSetting.Create(child.Id, keys[0], "Device", null, 1, true));
        await db.SaveChangesAsync();
        return new Seeded(tag, root.Id, child.Id, leaf.Id, root.Slug, child.Slug, leaf.Slug, keys);
    }

    /// <summary>Everything about these categories and their filter lists, as text.</summary>
    private async Task<string> SnapshotAsync(Seeded seed)
    {
        await using var db = harness.NewContext();
        Guid[] ids = [seed.Root, seed.Child, seed.Leaf];
        var categories = await db.Categories.AsNoTracking().Where(c => ids.Contains(c.Id)).OrderBy(c => c.Slug).ToListAsync();
        var facets = await db.CategoryFacetSettings.AsNoTracking().Where(f => ids.Contains(f.CategoryId)).ToListAsync();
        return string.Join('\n', categories
            .Select(c => $"{c.Slug}|{c.NameEn}|{c.NameAr}|{c.ParentId}|{c.IsActive}|{c.IsDraft}|{c.SortOrder}|{c.DescriptionHtml}|{c.DescriptionAr}|{c.ImageUrl}|{c.EffectiveImageUrl}")
            .Concat(facets.OrderBy(f => f.CategoryId).ThenBy(f => f.SortOrder).Select(f =>
                $"{f.Id}|{f.CategoryId}|{f.GroupKey}|{f.DisplayNameEn}|{f.DisplayNameAr}|{f.SortOrder}|{f.IsVisible}|{f.DependsOnGroupKey}|{f.DependsOnValues}")));
    }

    private async Task<string[]> VisibleAsync(Guid categoryId)
    {
        await using var db = harness.NewContext();
        return await db.CategoryFacetSettings.AsNoTracking().Where(f => f.CategoryId == categoryId && f.IsVisible).OrderBy(f => f.SortOrder).Select(f => f.GroupKey).ToArrayAsync();
    }

    /// <summary>Changes cells of an exported sheet, the row found by the text of one of its cells.</summary>
    private static byte[] Edit(byte[] file, string sheet, string row, params (string Header, string Value)[] cells)
    {
        using var workbook = new XLWorkbook(new MemoryStream(file));
        var ws = workbook.Worksheet(sheet);
        var line = ws.RowsUsed().First(r => r.CellsUsed().Any(c => c.GetString() == row));
        foreach (var (header, value) in cells)
        {
            line.Cell(ws.Row(1).CellsUsed().First(c => c.GetString() == header).Address.ColumnNumber).Value = value;
        }

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static List<Dictionary<string, string>> Read(byte[] file, string sheet)
    {
        using var workbook = new XLWorkbook(new MemoryStream(file));
        var ws = workbook.Worksheet(sheet);
        var headers = ws.Row(1).CellsUsed().Select(c => c.GetString()).ToList();
        return ws.RowsUsed().Skip(1).Select(r => headers.Select((h, i) => (h, r.Cell(i + 1).GetString())).ToDictionary(x => x.h, x => x.Item2)).ToList();
    }

    // ---------- Categories ----------

    [Fact]
    public async Task TheCategoriesExport_CarriesEveryColumn_AndCategoriesWithoutProducts()
    {
        var seed = await SeedAsync();

        var file = await harness.ExportSheetAsync(CatalogImportEntityType.Categories);

        using (var workbook = new XLWorkbook(new MemoryStream(file)))
        {
            Assert.Equal(["Categories", "Instructions"], workbook.Worksheets.Select(s => s.Name));
            Assert.Equal(ClientSheetsWriter.CategoryHeaders, workbook.Worksheet("Categories").Row(1).CellsUsed().Select(c => c.GetString()));
        }

        var rows = Read(file, "Categories");
        var root = rows.Single(r => r["Slug"] == seed.RootSlug);
        Assert.Equal(("999", "Active", "وصف", Html), (root["SortOrder"], root["Status"], root["DescriptionAR"], root["DescriptionEN"]));
        var child = rows.Single(r => r["Slug"] == seed.ChildSlug);
        Assert.Equal((seed.RootSlug, "Draft", seed.Keys[3], seed.Keys[2]), (child["ParentCategoryKey"], child["Status"], child["FilterGroups"], child["ExcludedFilterGroups"]));
        Assert.All(rows, r => Assert.Equal("Public", r["CategoryType"]));
        Assert.True(rows.FindIndex(r => r["Slug"] == seed.RootSlug) < rows.FindIndex(r => r["Slug"] == seed.ChildSlug));
    }

    [Fact]
    public async Task TheCategoriesExport_CanBeNarrowedToSomeCategories()
    {
        var seed = await SeedAsync();

        var rows = Read(await harness.ExportSheetAsync(CatalogImportEntityType.Categories, recordIds: [seed.Child]), "Categories");

        Assert.Equal(seed.ChildSlug, Assert.Single(rows)["Slug"]);
        Assert.Equal(seed.RootSlug, rows[0]["ParentCategoryKey"]);
    }

    [Fact]
    public async Task ReimportingTheCategoriesExport_ChangesNothing()
    {
        var seed = await SeedAsync();
        var before = await SnapshotAsync(seed);

        var outcome = await harness.ImportAsync(await harness.ExportSheetAsync(CatalogImportEntityType.Categories), CatalogImportEntityType.Categories);

        outcome.AssertCompleted();
        Assert.Equal((0, 0), (outcome.Report.NewCount, outcome.Report.UpdatedCount));
        Assert.Empty(outcome.Report.Warnings);
        Assert.Equal(before, await SnapshotAsync(seed));
    }

    [Fact]
    public async Task EditingOnlyTheSortOrder_LeavesTheDescriptionAndTheFilterListAlone()
    {
        var seed = await SeedAsync();
        var before = await SnapshotAsync(seed);
        var file = Edit(await harness.ExportSheetAsync(CatalogImportEntityType.Categories, recordIds: [seed.Root]), "Categories", seed.RootSlug, ("SortOrder", "7"));

        var outcome = await harness.ImportAsync(file, CatalogImportEntityType.Categories);

        outcome.AssertCompleted();
        Assert.Equal(["SortOrder"], outcome.Report.Rows.Single().Changes!.Select(c => c.Field));
        Assert.Equal(before.Replace("|999|", "|7|"), await SnapshotAsync(seed));
    }

    [Fact]
    public async Task ChangingTheFilterGroups_TouchesOnlyTheOnesThatDiffer()
    {
        var seed = await SeedAsync();
        // The child had "mode" added and "genre" dropped. Now it takes "genre" back, drops "platform", and adds "region".
        var file = Edit(
            await harness.ExportSheetAsync(CatalogImportEntityType.Categories, recordIds: [seed.Child]), "Categories", seed.ChildSlug,
            ("FilterGroups", $"{seed.Keys[3]}; {seed.Keys[1].ToUpperInvariant()}"), ("ExcludedFilterGroups", seed.Keys[0]));

        var outcome = await harness.ImportAsync(file, CatalogImportEntityType.Categories);

        outcome.AssertCompleted();
        var change = Assert.Single(outcome.Report.Rows.Single().Changes!);
        Assert.Equal(("FilterGroups", $"{seed.Keys[3]}; {seed.Keys[0]}"), (change.Field, change.Before));
        Assert.Equal([seed.Keys[3], seed.Keys[2], seed.Keys[1]], await VisibleAsync(seed.Child));
        await using var db = harness.NewContext();
        var rows = await db.CategoryFacetSettings.AsNoTracking().Where(f => f.CategoryId == seed.Child).ToListAsync();
        Assert.Equal("Mode", rows.Single(r => r.GroupKey == seed.Keys[3]).DisplayNameEn);
        // Dropped, not forgotten: its name comes back if it is shown again.
        Assert.Equal((false, "Device"), (rows.Single(r => r.GroupKey == seed.Keys[0]).IsVisible, rows.Single(r => r.GroupKey == seed.Keys[0]).DisplayNameEn));
        // What it takes over from its parent comes with the parent's name and condition.
        Assert.Equal(("Genre!", seed.Keys[0]), (rows.Single(r => r.GroupKey == seed.Keys[2]).DisplayNameEn, rows.Single(r => r.GroupKey == seed.Keys[2]).DependsOnGroupKey));
        Assert.True(await db.FilterListHistories.AnyAsync(h => h.CategoryId == seed.Child));
    }

    [Fact]
    public async Task UndoingACategoryImport_BringsBackTheFilterListWithItsLabelsAndOrder()
    {
        var seed = await SeedAsync();
        var before = await SnapshotAsync(seed);

        (await harness.ImportAsync(CatalogImportHarness.Sheet("Categories", Row(("CategoryKey", seed.RootSlug), ("Slug", seed.RootSlug),
            ("FilterGroups", $"{seed.Keys[3]};{seed.Keys[1]}"), ("SortOrder", "4")), Row(("CategoryKey", seed.ChildSlug), ("Slug", seed.ChildSlug), ("ClearFields", "FilterGroups"))),
            CatalogImportEntityType.Categories)).AssertCompleted();
        Assert.NotEqual(before, await SnapshotAsync(seed));

        await using var db = harness.NewContext();
        await harness.RestoreAsync(new((await db.CatalogOperations.OrderByDescending(o => o.OccurredOnUtc).FirstAsync()).Id));
        Assert.Equal(before, await SnapshotAsync(seed));
    }

    [Fact]
    public async Task TheTreesCount_IsWhatTheProductsPageLists()
    {
        var seed = await SeedAsync();
        await using (var db = harness.NewContext())
        {
            Product Add(string name)
            {
                var product = Product.Create("م", $"{name} {seed.Tag}", "و", "d", 5m, seed.Root);
                product.SetAdditionalCategories([seed.Leaf]);
                db.Add(product);
                return product;
            }

            var target = Add("Kept");
            Add("Waiting for a merge").SetPendingMerge(target.Id);
            var deleted = Add("Deleted");
            await db.SaveChangesAsync();
            db.Remove(deleted);
            await db.SaveChangesAsync();
        }

        await using var read = harness.NewContext();
        var tree = (await new GetCategoryTreeQueryHandler(read).Handle(new GetCategoryTreeQuery(), default)).Value;
        foreach (var id in new[] { seed.Root, seed.Leaf })
        {
            Assert.Equal(1, await ProductQueryFilters.ApplyBaseFilters(read.Products, null, id, null, db: read).CountAsync());
            Assert.Equal(1, tree.Single(c => c.Id == id).ProductCount);
        }
    }

    [Fact]
    public async Task ACategoryThatInherited_AndDropsEverything_ShowsNoFilters_InsteadOfInheritingAgain()
    {
        var seed = await SeedAsync();
        var file = CatalogImportHarness.Sheet("Categories", Row(
            ("CategoryKey", seed.LeafSlug), ("Slug", seed.LeafSlug), ("ExcludedFilterGroups", $"{seed.Keys[3]};{seed.Keys[0]}")));

        (await harness.ImportAsync(file, CatalogImportEntityType.Categories)).AssertCompleted();

        Assert.Empty(await VisibleAsync(seed.Leaf));
        await using (var db = harness.NewContext())
        {
            Assert.Equal(2, await db.CategoryFacetSettings.CountAsync(f => f.CategoryId == seed.Leaf));
        }

        var row = Read(await harness.ExportSheetAsync(CatalogImportEntityType.Categories, recordIds: [seed.Leaf]), "Categories").Single();
        Assert.Equal(new[] { seed.Keys[0], seed.Keys[3] }.Order(), row["ExcludedFilterGroups"].Split(';', StringSplitOptions.TrimEntries).Order());
    }

    [Fact]
    public async Task AFilterNobodyKnows_IsReportedAndLeftOut()
    {
        var seed = await SeedAsync();
        var file = CatalogImportHarness.Sheet("Categories", Row(("CategoryKey", seed.LeafSlug), ("Slug", seed.LeafSlug), ("FilterGroups", $"nosuch;{seed.Keys[1]}")));

        var outcome = await harness.ImportAsync(file, CatalogImportEntityType.Categories);

        outcome.AssertCompleted();
        Assert.Contains(outcome.Report.Warnings, w => w.Contains("nosuch"));
        Assert.Equal([seed.Keys[3], seed.Keys[0], seed.Keys[1]], await VisibleAsync(seed.Leaf));
    }

    [Fact]
    public async Task MovingACategory_GivesItTheNewParentsPicture_AndKeepsItsFilters()
    {
        var seed = await SeedAsync();
        var other = await SeedAsync();
        var file = Edit(
            await harness.ExportSheetAsync(CatalogImportEntityType.Categories, recordIds: [seed.Child]), "Categories", seed.ChildSlug,
            ("ParentCategoryKey", other.RootSlug), ("FilterGroups", ""), ("ExcludedFilterGroups", ""));
        var filters = await VisibleAsync(seed.Child);

        (await harness.ImportAsync(file, CatalogImportEntityType.Categories)).AssertCompleted();

        await using var db = harness.NewContext();
        var moved = await db.Categories.AsNoTracking().SingleAsync(c => c.Id == seed.Child);
        Assert.Equal((other.Root, $"/uploads/{other.Tag}.png"), (moved.ParentId, moved.EffectiveImageUrl));
        Assert.Equal($"/uploads/{other.Tag}.png", (await db.Categories.AsNoTracking().SingleAsync(c => c.Id == seed.Leaf)).EffectiveImageUrl);
        Assert.Equal(filters, await VisibleAsync(seed.Child));
    }

    [Fact]
    public async Task ASortOrderThatIsNotANumber_IsRefused()
    {
        var seed = await SeedAsync();

        var outcome = await harness.ImportAsync(
            CatalogImportHarness.Sheet("Categories", Row(("CategoryKey", seed.LeafSlug), ("Slug", seed.LeafSlug), ("SortOrder", "first"))), CatalogImportEntityType.Categories);

        Assert.Contains("SortOrder", outcome.Report.Rows.Single().Errors.Single());
    }

    [Fact]
    public async Task ANewCategory_StartsInactive_WithItsParentsPicture_AndTheOrderItAskedFor()
    {
        var seed = await SeedAsync();

        (await harness.ImportAsync(
            CatalogImportHarness.Sheet("Categories", Row(("NameEN", $"New {seed.Tag}"), ("CategoryKey", "N"), ("ParentCategoryKey", seed.RootSlug), ("SortOrder", "999"))),
            CatalogImportEntityType.Categories)).AssertCompleted();

        await using var db = harness.NewContext();
        var created = await db.Categories.AsNoTracking().SingleAsync(c => c.NameEn == $"New {seed.Tag}");
        Assert.Equal((false, 999, $"/uploads/{seed.Tag}.png"), (created.IsActive, created.SortOrder, created.EffectiveImageUrl));
    }

    [Fact]
    public async Task ASheetWithOnlySlugAndStatus_ChangesTheStatus()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        async Task<(bool, string)> SavedAsync()
        {
            await using var db = harness.NewContext();
            var saved = await db.Categories.AsNoTracking().SingleAsync(c => c.Slug == $"plain-{tag}");
            return (saved.IsActive, saved.NameEn);
        }

        (await harness.ImportAsync(
            CatalogImportHarness.Sheet("Categories", Row(("NameEN", $"Plain {tag}"), ("Slug", $"plain-{tag}"), ("Status", "Active"))),
            CatalogImportEntityType.Categories)).AssertCompleted();
        Assert.Equal((true, $"Plain {tag}"), await SavedAsync());

        (await harness.ImportAsync(
            CatalogImportHarness.Sheet("Categories", Row(("Slug", $"plain-{tag}"), ("Status", "Inactive"))),
            CatalogImportEntityType.Categories)).AssertCompleted();
        Assert.Equal((false, $"Plain {tag}"), await SavedAsync());
    }

    [Fact]
    public async Task TheOldSixColumnSheet_IsStillRead()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];

        (await harness.ImportAsync(
            CatalogImportHarness.Sheet("Categories", Row(("NameEn", $"Old {tag}"), ("NameAr", "قديم"), ("Slug", $"old-{tag}"), ("ParentSlug", ""), ("IsActive", "true"), ("SortOrder", "4"))),
            CatalogImportEntityType.Categories)).AssertCompleted();

        await using var db = harness.NewContext();
        var saved = await db.Categories.AsNoTracking().SingleAsync(c => c.Slug == $"old-{tag}");
        Assert.Equal((true, 4, "قديم"), (saved.IsActive, saved.SortOrder, saved.NameAr));
    }

    // ---------- Internal categories ----------

    private sealed record Internals(string Tag, Guid Suppliers, Guid Types, Guid Codes, Guid OtherCodes, Guid ProductId);

    /// <summary>Two internal categories share the name "Codes", each under its own parent; a product is in the first one.</summary>
    private async Task<Internals> SeedInternalAsync()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var db = harness.NewContext();
        var suppliers = ProductCollection.Create($"Suppliers {tag}", "Who sells it", "info", "pi pi-truck", null, 7);
        var types = ProductCollection.Create($"Types {tag}", null, "blue", null, null, 8); // a colour the old import let through
        var codes = ProductCollection.Create($"Codes {tag}", null, "danger", "pi pi-tag", suppliers.Id, 2);
        var otherCodes = ProductCollection.Create($"Codes {tag}", null, null, null, types.Id, 1);
        var category = Category.Create("ف", $"Shelf {tag}", $"shelf-{tag}");
        var product = Product.Create("م", $"Item {tag}", "و", "d", 10m, category.Id);
        product.SetParentSku($"IT-{tag}");
        product.SetCollections([codes.Id]);
        db.AddRange(suppliers, types, codes, otherCodes, category, product);
        await db.SaveChangesAsync();
        return new Internals(tag, suppliers.Id, types.Id, codes.Id, otherCodes.Id, product.Id);
    }

    private async Task<string> SnapshotAsync(Internals seed)
    {
        await using var db = harness.NewContext();
        var rows = await db.ProductCollections.AsNoTracking().Where(c => c.Name.Contains(seed.Tag)).OrderBy(c => c.Id).ToListAsync();
        var product = await db.Products.AsNoTracking().Include(p => p.Collections).SingleAsync(p => p.Id == seed.ProductId);
        return string.Join('\n', rows.Select(c => $"{c.Id}|{c.Name}|{c.Description}|{c.Color}|{c.Icon}|{c.ParentId}|{c.SortOrder}|{c.IsSystem}"))
            + "\n" + string.Join(',', product.Collections.Select(c => c.CollectionId));
    }

    [Fact]
    public async Task TheInternalCategoriesTemplateAndExport_HaveTheSameColumns()
    {
        await SeedInternalAsync();
        string[] Headers(byte[] file)
        {
            using var workbook = new XLWorkbook(new MemoryStream(file));
            return workbook.Worksheet("Internal Categories").Row(1).CellsUsed().Select(c => c.GetString()).ToArray();
        }

        var template = new CatalogImportTemplateGenerator().Generate(CatalogImportEntityType.Collections, new([], [], [], [], [], ["USD"], [], []));

        Assert.Equal(Headers(template), Headers(await harness.ExportSheetAsync(CatalogImportEntityType.Collections)));
        Assert.Contains("Color", Headers(template));
    }

    [Fact]
    public async Task ReimportingTheInternalCategoriesExport_ChangesNothing_EvenWhenTwoShareAName()
    {
        var seed = await SeedInternalAsync();
        var before = await SnapshotAsync(seed);

        var outcome = await harness.ImportAsync(await harness.ExportSheetAsync(CatalogImportEntityType.Collections), CatalogImportEntityType.Collections);

        outcome.AssertCompleted();
        Assert.Equal((0, 0), (outcome.Report.NewCount, outcome.Report.UpdatedCount));
        Assert.Equal(before, await SnapshotAsync(seed));
    }

    [Fact]
    public async Task AProductKeepsItsInternalCategory_WhenAnotherOneSharesTheName()
    {
        var seed = await SeedInternalAsync();
        var before = await SnapshotAsync(seed);

        var outcome = await harness.ImportAsync(await harness.ExportAsync(seed.ProductId));

        outcome.AssertCompleted();
        Assert.Equal(before, await SnapshotAsync(seed));
        Assert.DoesNotContain(outcome.Report.Rows, r => r.EntityType == "Product" && r.Status != CatalogImportRowStatus.Duplicate);
    }

    [Fact]
    public async Task ASharedInternalCategoryName_IsReported_InsteadOfPickingOne()
    {
        var seed = await SeedInternalAsync();

        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", $"IT-{seed.Tag}"), ("RecordType", "Parent"), ("InternalCategories", $"Codes {seed.Tag}"))));

        Assert.Contains("more than one", outcome.Report.Rows.Single(r => r.EntityType == "Product").Errors.Single());
    }

    [Fact]
    public async Task RenamingMovingAndColouringAnInternalCategory_ChangesThatOne_AndItsProductsStay()
    {
        var seed = await SeedInternalAsync();
        var file = Edit(
            await harness.ExportSheetAsync(CatalogImportEntityType.Collections, recordIds: [seed.Suppliers]), "Internal Categories", $"Suppliers {seed.Tag}",
            ("Name", $"Vendors {seed.Tag}"), ("Parent", $"Types {seed.Tag}"), ("Color", "Blue"), ("SortOrder", "12"));

        var outcome = await harness.ImportAsync(file, CatalogImportEntityType.Collections);

        outcome.AssertCompleted();
        await using var db = harness.NewContext();
        var changed = await db.ProductCollections.AsNoTracking().SingleAsync(c => c.Id == seed.Suppliers);
        Assert.Equal(($"Vendors {seed.Tag}", (Guid?)seed.Types, "info", 12), (changed.Name, changed.ParentId, changed.Color, changed.SortOrder));
        Assert.Equal(4, await db.ProductCollections.CountAsync(c => c.Name.Contains(seed.Tag)));
        Assert.Equal(seed.Codes, (await db.Products.AsNoTracking().Include(p => p.Collections).SingleAsync(p => p.Id == seed.ProductId)).Collections.Single().CollectionId);
    }

    [Theory]
    [InlineData("Amber", "warning")]
    [InlineData("price-blue", "price-blue")]
    [InlineData("#22C55E", "#22C55E")]
    public async Task AColour_IsStoredTheWayThePageShowsIt(string cell, string stored)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];

        (await harness.ImportAsync(
            CatalogImportHarness.Sheet("Internal Categories", Row(("Name", $"Tinted {tag}"), ("Color", cell), ("SortOrder", "7"))), CatalogImportEntityType.Collections)).AssertCompleted();

        await using var db = harness.NewContext();
        var created = await db.ProductCollections.AsNoTracking().SingleAsync(c => c.Name == $"Tinted {tag}");
        Assert.Equal((stored, 7), (created.Color, created.SortOrder));
    }

    [Theory]
    [InlineData("Color", "sparkly", "Color")]
    [InlineData("SortOrder", "x", "SortOrder")]
    [InlineData("Parent", "Nobody at all", "was not found")]
    public async Task AnInternalCategoryValueThatMakesNoSense_IsRefused(string column, string value, string message)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];

        var outcome = await harness.ImportAsync(
            CatalogImportHarness.Sheet("Internal Categories", Row(("Name", $"Odd {tag}"), (column, value))), CatalogImportEntityType.Collections);

        Assert.Contains(message, outcome.Report.Rows.Single().Errors.Single());
    }

    [Fact]
    public async Task AnInternalCategoryUnderItsOwnChild_IsRefused()
    {
        var seed = await SeedInternalAsync();
        var file = Edit(
            await harness.ExportSheetAsync(CatalogImportEntityType.Collections, recordIds: [seed.Suppliers, seed.Codes]), "Internal Categories", $"Suppliers {seed.Tag}",
            ("Parent", $"INT-{seed.Codes.ToString("N")[..8].ToUpperInvariant()}"));

        var outcome = await harness.ImportAsync(file, CatalogImportEntityType.Collections);

        Assert.Contains(outcome.Report.Rows.SelectMany(r => r.Errors), e => e.Contains("loop"));
    }

    [Fact]
    public async Task ABlankCell_KeepsWhatIsThere_AndClearFieldsEmptiesIt()
    {
        var seed = await SeedInternalAsync();
        var key = $"INT-{seed.Codes.ToString("N")[..8].ToUpperInvariant()}";
        var before = await SnapshotAsync(seed);

        (await harness.ImportAsync(CatalogImportHarness.Sheet("Internal Categories", Row(("Key", key), ("Name", ""), ("Parent", ""), ("Color", ""), ("SortOrder", "2"))), CatalogImportEntityType.Collections)).AssertCompleted();
        Assert.Equal(before, await SnapshotAsync(seed));

        (await harness.ImportAsync(CatalogImportHarness.Sheet("Internal Categories", Row(("Key", key), ("ClearFields", "Parent; Color; Icon"))), CatalogImportEntityType.Collections)).AssertCompleted();
        await using var db = harness.NewContext();
        var cleared = await db.ProductCollections.AsNoTracking().SingleAsync(c => c.Id == seed.Codes);
        Assert.Equal((null, null, null), (cleared.ParentId, cleared.Color, cleared.Icon));
    }

    [Fact]
    public async Task ANewBranch_IsBuiltFromKeysInTheFile_AndTheOldLayoutStillReads()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];

        (await harness.ImportAsync(CatalogImportHarness.Sheet("Internal Categories",
            Row(("Key", "K-LEAF"), ("Name", $"Deep {tag}"), ("Parent", "K-TOP")), Row(("Key", "K-TOP"), ("Name", $"Top {tag}"))), CatalogImportEntityType.Collections)).AssertCompleted();
        (await harness.ImportAsync(CatalogImportHarness.Sheet("Collections",
            Row(("Name", $"Old {tag}"), ("Description", "x"), ("Color", ""), ("Icon", ""), ("ParentName", $"Top {tag}"), ("SortOrder", "4"))), CatalogImportEntityType.Collections)).AssertCompleted();

        await using var db = harness.NewContext();
        var top = await db.ProductCollections.AsNoTracking().SingleAsync(c => c.Name == $"Top {tag}");
        Assert.Equal(2, await db.ProductCollections.CountAsync(c => c.ParentId == top.Id));
    }
}
