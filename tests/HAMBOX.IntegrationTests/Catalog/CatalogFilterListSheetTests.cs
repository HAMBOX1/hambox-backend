using ClosedXML.Excel;
using HAMBOX.Modules.Catalog.Application.Features.History;
using HAMBOX.Modules.Catalog.Application.Features.ImportExport;
using HAMBOX.Modules.Catalog.Application.Features.Products.GetProductFacets;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Catalog.Infrastructure.Packaging;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.IntegrationTests.Catalog;

/// <summary>What the filter list tests share: categories with lists of their own and an inherited one, and how to read and write the sheet.</summary>
public abstract class FilterListSheetTestBase(CatalogImportHarness harness)
{
    protected const string Default = "(default)";

    protected CatalogImportHarness Harness => harness;

    protected sealed record Seeded(string Tag, Guid Root, Guid Child, Guid Leaf, string RootSlug, string ChildSlug, string LeafSlug, string[] Keys);

    /// <summary>
    /// Root (own list: genre when platform is xbox, platform, region hidden) → Child (own list: mode, platform) → Leaf (follows Child).
    /// Every filter is in the library with the values xbox, 1-5 and 15; "option" is a product option group.
    /// </summary>
    protected async Task<Seeded> SeedAsync()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        string[] keys = [$"platform{tag}", $"region{tag}", $"genre{tag}", $"mode{tag}", $"option{tag}"];
        await using var db = harness.NewContext();
        var root = Category.Create("جذر", $"Root {tag}", $"root-{tag}");
        root.SetSortOrder(7);
        var child = Category.Create("ابن", $"Child {tag}", $"child-{tag}", root.Id);
        child.SetDraft(true);
        var leaf = Category.Create("ورقة", $"Leaf {tag}", $"leaf-{tag}", child.Id);
        db.AddRange(root, child, leaf);
        foreach (var key in keys[..4])
        {
            var definition = FilterDefinition.Create(key, $"Name {key}", null);
            definition.AddValue("xbox", "Xbox, all", null, 0);
            definition.AddValue("1-5", "1-5", null, 1);
            definition.AddValue("15", "15", null, 2);
            db.Add(definition);
        }

        var product = Product.Create("م", $"P {tag}", "d", "d", 5m, leaf.Id);
        var group = ProductOptionGroup.Create(product.Id, keys[4], "Option");
        group.AddOption("a", "A");
        db.AddRange(product, group);
        db.AddRange(
            CategoryFacetSetting.Create(root.Id, keys[2], "Genre!", "النوع", 0, true, keys[0], ["xbox"]),
            CategoryFacetSetting.Create(root.Id, keys[0], null, null, 1, true),
            CategoryFacetSetting.Create(root.Id, keys[1], "Hidden one", null, 2, false),
            CategoryFacetSetting.Create(child.Id, keys[3], "Mode", null, 0, true),
            CategoryFacetSetting.Create(child.Id, keys[0], "Device", null, 1, true));
        await db.SaveChangesAsync();
        return new Seeded(tag, root.Id, child.Id, leaf.Id, root.Slug, child.Slug, leaf.Slug, keys);
    }

    protected static Dictionary<string, string> Row(string category, string filter, params (string Header, string Value)[] cells) =>
        cells.Append(("CategorySlug", category)).Append(("FilterKey", filter)).ToDictionary(c => c.Item1, c => c.Item2);

    protected Task<CatalogImportHarness.ImportOutcome> ImportAsync(params Dictionary<string, string>[] rows) =>
        harness.ImportAsync(CatalogImportHarness.Sheet("Filter Lists", rows), CatalogImportEntityType.FilterLists);

    protected async Task<List<Dictionary<string, string>>> ExportAsync(params Guid[] categories) =>
        Read(await harness.ExportSheetAsync(CatalogImportEntityType.FilterLists, recordIds: categories.Length == 0 ? null : categories));

    protected static List<Dictionary<string, string>> Read(byte[] file)
    {
        using var workbook = new XLWorkbook(new MemoryStream(file));
        var ws = workbook.Worksheet("Filter Lists");
        var headers = ws.Row(1).CellsUsed().Select(c => c.GetString()).ToList();
        return ws.RowsUsed().Skip(1).Select(r => headers.Select((h, i) => (h, r.Cell(i + 1).GetString())).ToDictionary(x => x.h, x => x.Item2)).ToList();
    }

    /// <summary>A category's own list, one line per filter in order: key, visibility, names and condition. Empty when it follows another list.</summary>
    protected async Task<string[]> ListAsync(Guid categoryId)
    {
        await using var db = harness.NewContext();
        return (await db.CategoryFacetSettings.AsNoTracking().Where(f => f.CategoryId == categoryId).OrderBy(f => f.SortOrder).ToListAsync())
            .Select(f => $"{f.GroupKey}{(f.IsVisible ? "" : " hidden")}{(f.DisplayNameEn is null ? "" : $" en={f.DisplayNameEn}")}{(f.DisplayNameAr is null ? "" : $" ar={f.DisplayNameAr}")}"
                + (f.IsSearchable ? " search" : "")
                + (f.DependsOnGroupKey is null ? "" : $" when {f.DependsOnGroupKey}={string.Join("|", f.GetDependsOnValues())}"))
            .ToArray();
    }

    /// <summary>Everything an import of filter lists must never touch, and the lists themselves with their ids.</summary>
    protected async Task<string> SnapshotAsync(Seeded seed, bool lists = true)
    {
        await using var db = harness.NewContext();
        Guid[] ids = [seed.Root, seed.Child, seed.Leaf];
        var lines = (await db.Categories.AsNoTracking().Where(c => ids.Contains(c.Id)).OrderBy(c => c.Slug).ToListAsync())
            .Select(c => $"{c.Id}|{c.Slug}|{c.NameEn}|{c.NameAr}|{c.ParentId}|{c.IsActive}|{c.IsDraft}|{c.SortOrder}|{c.DescriptionHtml}|{c.DescriptionAr}").ToList();
        lines.AddRange((await db.Products.AsNoTracking().Where(p => p.CategoryId == seed.Leaf).ToListAsync()).Select(p => $"{p.Id}|{p.NameEn}|{p.Status}|{p.CategoryId}"));
        lines.AddRange((await db.FilterDefinitions.AsNoTracking().Include(d => d.Values).Where(d => seed.Keys.Contains(d.Key)).OrderBy(d => d.Key).ToListAsync())
            .Select(d => $"{d.Id}|{d.Key}|{d.NameEn}|{d.IsActive}|{string.Join(",", d.Values.OrderBy(v => v.SortOrder).Select(v => $"{v.Id}{v.Value}{v.LabelEn}{v.IsActive}"))}"));
        if (lists)
        {
            lines.AddRange((await db.CategoryFacetSettings.AsNoTracking().OrderBy(f => f.CategoryId).ThenBy(f => f.SortOrder).ToListAsync())
                .Select(f => $"{f.Id}|{f.CategoryId}|{f.GroupKey}|{f.DisplayNameEn}|{f.DisplayNameAr}|{f.SortOrder}|{f.IsVisible}|{f.DependsOnGroupKey}|{f.DependsOnValues}|{f.IsSearchable}"));
        }

        return string.Join('\n', lines);
    }

    protected static CatalogImportRowResult Result(CatalogImportHarness.ImportOutcome outcome, int row = 2) => outcome.Report.Rows.First(r => r.RowNumber == row);

    protected static string? Change(CatalogImportHarness.ImportOutcome outcome, string field, int row = 2) =>
        Result(outcome, row).Changes?.Where(c => c.Field == field).Select(c => $"{c.Before} > {c.After}").SingleOrDefault();

    protected static void AssertRefused(CatalogImportHarness.ImportOutcome outcome, string message, int row = 2)
    {
        Assert.Equal(CatalogPackageJobStatus.Failed, outcome.Status);
        Assert.Contains(Result(outcome, row).Errors, e => e.Contains(message, StringComparison.OrdinalIgnoreCase));
    }

    protected async Task UndoLastAsync()
    {
        await using var db = harness.NewContext();
        await harness.RestoreAsync(new CatalogRestoreRequest((await db.CatalogOperations.OrderByDescending(o => o.OccurredOnUtc).FirstAsync()).Id));
    }
}

/// <summary>The Filter Lists sheet: which filters a category shows, in what order, under what names and when.</summary>
public sealed class CatalogFilterListSheetTests(CatalogImportHarness harness) : FilterListSheetTestBase(harness), IClassFixture<CatalogImportHarness>
{
    // ---------- export and round trip ----------

    [Fact]
    public async Task TheExport_ShowsOwnAndInheritedLists_WithEverySetting()
    {
        var seed = await SeedAsync();

        var file = await Harness.ExportSheetAsync(CatalogImportEntityType.FilterLists);

        using (var workbook = new XLWorkbook(new MemoryStream(file)))
        {
            Assert.Equal(["Filter Lists", "Filters", "Instructions"], workbook.Worksheets.Select(s => s.Name));
            Assert.Equal(ClientSheetsWriter.FilterListHeaders, workbook.Worksheet("Filter Lists").Row(1).CellsUsed().Select(c => c.GetString()));
            var keys = workbook.Worksheet("Filters").Column(1).CellsUsed().Select(c => c.GetString()).ToList();
            Assert.All(seed.Keys, k => Assert.Contains(k, keys));
        }

        var rows = Read(file);
        var root = rows.Where(r => r["CategorySlug"] == seed.RootSlug).ToList();
        Assert.Equal([seed.Keys[2], seed.Keys[0], seed.Keys[1]], root.Select(r => r["FilterKey"]));
        Assert.Equal(["1", "2", "3"], root.Select(r => r["SortOrder"]));
        Assert.Equal(["yes", "yes", "no"], root.Select(r => r["Visible"]));
        Assert.Equal(("Genre!", "النوع", seed.Keys[0], "xbox", "Own"), (root[0]["NameEN"], root[0]["NameAR"], root[0]["ShowWhenFilter"], root[0]["ShowWhenValues"], root[0]["ListState"]));
        Assert.Equal(($"Root {seed.Tag}", $"Name {seed.Keys[2]}"), (root[0]["CategoryName"], root[0]["FilterName"]));
        var leaf = Assert.Single(rows, r => r["CategorySlug"] == seed.LeafSlug);
        Assert.Equal(("", $"Inherited from {seed.ChildSlug}"), (leaf["FilterKey"], leaf["ListState"]));
        Assert.Equal(Default, rows[0]["CategorySlug"]);
        Assert.All(rows, r => Assert.Equal("", r["Operation"]));
    }

    [Fact]
    public async Task TheExport_CanBeNarrowedToSomeCategories()
    {
        var seed = await SeedAsync();

        var rows = await ExportAsync(seed.Child);

        Assert.Equal([seed.ChildSlug, seed.ChildSlug], rows.Select(r => r["CategorySlug"]));
    }

    [Fact]
    public async Task ReimportingTheExport_ChangesNothing_EvenWithAFilterThatNoLongerExists()
    {
        var seed = await SeedAsync();
        await using (var db = Harness.NewContext())
        {
            db.Add(CategoryFacetSetting.Create(seed.Child, $"gone{seed.Tag}", "Old", null, 2, true, $"lost{seed.Tag}", ["x"]));
            await db.SaveChangesAsync();
        }

        var before = await SnapshotAsync(seed);

        var outcome = await Harness.ImportAsync(await Harness.ExportSheetAsync(CatalogImportEntityType.FilterLists), CatalogImportEntityType.FilterLists);

        outcome.AssertCompleted();
        Assert.All(outcome.Report.Rows, r => Assert.Equal(CatalogImportRowStatus.Duplicate, r.Status));
        Assert.Equal(before, await SnapshotAsync(seed));
    }

    [Fact]
    public async Task AnOldExport_DoesNotUndoALaterCustomList()
    {
        var seed = await SeedAsync();
        var file = await Harness.ExportSheetAsync(CatalogImportEntityType.FilterLists, recordIds: [seed.Leaf]);
        (await ImportAsync(Row(seed.LeafSlug, seed.Keys[1]))).AssertCompleted();
        var custom = await ListAsync(seed.Leaf);

        (await Harness.ImportAsync(file, CatalogImportEntityType.FilterLists)).AssertCompleted();

        Assert.Equal(custom, await ListAsync(seed.Leaf));
        Assert.NotEmpty(custom);
    }

    // ---------- add and update ----------

    [Fact]
    public async Task ARow_ChangesOnlyTheCellsItFills_AndNothingButTheList()
    {
        var seed = await SeedAsync();
        var around = await SnapshotAsync(seed, lists: false);
        var child = await ListAsync(seed.Child);

        var outcome = await ImportAsync(Row(seed.RootSlug, seed.Keys[2], ("NameAR", "نوع اللعبة")));

        outcome.AssertCompleted();
        Assert.Equal(CatalogImportRowStatus.Updated, Result(outcome).Status);
        Assert.Equal("النوع > نوع اللعبة", Change(outcome, "NameAR"));
        Assert.Single(Result(outcome).Changes!);
        Assert.Equal([$"{seed.Keys[2]} en=Genre! ar=نوع اللعبة when {seed.Keys[0]}=xbox", seed.Keys[0], $"{seed.Keys[1]} hidden en=Hidden one"], await ListAsync(seed.Root));
        Assert.Equal(child, await ListAsync(seed.Child));
        Assert.Equal(around, await SnapshotAsync(seed, lists: false));
    }

    [Fact]
    public async Task ANewFilter_IsAddedAtItsPlace_WithNamesAndACondition_AndImportingAgainAddsNothing()
    {
        var seed = await SeedAsync();
        var row = Row(seed.ChildSlug, seed.Keys[4], ("SortOrder", "2"), ("NameEN", "Pack"), ("NameAR", "الباقة"), ("ShowWhenFilter", seed.Keys[0]), ("ShowWhenValues", "Xbox, all|1-5"));

        var outcome = await ImportAsync(row);

        outcome.AssertCompleted();
        Assert.Equal(CatalogImportRowStatus.New, Result(outcome).Status);
        Assert.Equal($" > {seed.Keys[0]} = xbox|1-5", Change(outcome, "ShowWhen"));
        string[] expected = [$"{seed.Keys[3]} en=Mode", $"{seed.Keys[4]} en=Pack ar=الباقة when {seed.Keys[0]}=xbox|1-5", $"{seed.Keys[0]} en=Device"];
        Assert.Equal(expected, await ListAsync(seed.Child));

        var again = await ImportAsync(row);

        again.AssertCompleted();
        Assert.Equal(CatalogImportRowStatus.Duplicate, Result(again).Status);
        Assert.Equal(expected, await ListAsync(seed.Child));
    }

    [Fact]
    public async Task TheSearchBox_IsOffUntilASheetAsksForIt_AndStaysOnWhenAFileDoesNotMentionIt()
    {
        var seed = await SeedAsync();
        Assert.Equal(["no", "no"], (await ExportAsync(seed.Child)).Select(r => r["SearchBox"]));

        var outcome = await ImportAsync(Row(seed.ChildSlug, seed.Keys[3], ("SearchBox", "yes")));

        outcome.AssertCompleted();
        Assert.Equal("no > yes", Change(outcome, "SearchBox"));
        Assert.Single(Result(outcome).Changes!);
        Assert.Equal(["yes", "no"], (await ExportAsync(seed.Child)).Select(r => r["SearchBox"]));

        // A sheet from before the column existed, a move, and a whole replaced list all leave it as it is.
        (await ImportAsync(Row(seed.ChildSlug, seed.Keys[3], ("NameEN", "Play")))).AssertCompleted();
        (await ImportAsync(Row(seed.ChildSlug, seed.Keys[3], ("Operation", "Replace")))).AssertCompleted();
        Assert.Equal([$"{seed.Keys[3]} en=Play search"], await ListAsync(seed.Child));

        AssertRefused(await ImportAsync(Row(seed.ChildSlug, seed.Keys[3], ("SearchBox", "maybe"))), "SearchBox must be yes or no, not 'maybe'.");
        (await ImportAsync(Row(seed.ChildSlug, seed.Keys[3], ("SearchBox", "no")))).AssertCompleted();
        Assert.Equal([$"{seed.Keys[3]} en=Play"], await ListAsync(seed.Child));
    }

    [Fact]
    public async Task MovingOneFilter_PutsItExactlyThere()
    {
        var seed = await SeedAsync();

        (await ImportAsync(Row(seed.RootSlug, seed.Keys[2], ("SortOrder", "3")))).AssertCompleted();
        Assert.Equal([seed.Keys[0], seed.Keys[1], seed.Keys[2]], (await ListAsync(seed.Root)).Select(l => l.Split(' ')[0]));

        var outcome = await ImportAsync(Row(seed.RootSlug, seed.Keys[1], ("SortOrder", "1")));
        Assert.Equal([seed.Keys[1], seed.Keys[0], seed.Keys[2]], (await ListAsync(seed.Root)).Select(l => l.Split(' ')[0]));
        Assert.Equal("2 > 1", Change(outcome, "SortOrder"));
    }

    [Fact]
    public async Task AWholeSheetRenumbered_FollowsItsNumbers()
    {
        var seed = await SeedAsync();

        (await ImportAsync(
            Row(seed.RootSlug, seed.Keys[2], ("SortOrder", "30")),
            Row(seed.RootSlug, seed.Keys[0], ("SortOrder", "20")),
            Row(seed.RootSlug, seed.Keys[1], ("SortOrder", "10")))).AssertCompleted();

        Assert.Equal([seed.Keys[1], seed.Keys[0], seed.Keys[2]], (await ListAsync(seed.Root)).Select(l => l.Split(' ')[0]));
    }

    [Fact]
    public async Task ClearFields_EmptiesNamesAndConditions()
    {
        var seed = await SeedAsync();

        (await ImportAsync(Row(seed.RootSlug, seed.Keys[2], ("ClearFields", "NameEN; NameAR; ShowWhen")))).AssertCompleted();

        Assert.Equal(seed.Keys[2], (await ListAsync(seed.Root))[0]);
    }

    // ---------- inheritance ----------

    [Fact]
    public async Task ChangingAFilterOfAnInheritingCategory_StartsFromTheListItFollows()
    {
        var seed = await SeedAsync();

        var outcome = await ImportAsync(Row(seed.LeafSlug, seed.Keys[0], ("NameEN", "Console")));

        outcome.AssertCompleted();
        Assert.Equal([$"{seed.Keys[3]} en=Mode", $"{seed.Keys[0]} en=Console"], await ListAsync(seed.Leaf));
        Assert.StartsWith($"Inherited from {seed.ChildSlug}", Change(outcome, "FilterList"));
        Assert.Contains("> Own", Change(outcome, "FilterList"));
        Assert.Equal([$"{seed.Keys[3]} en=Mode", $"{seed.Keys[0]} en=Device"], await ListAsync(seed.Child));
    }

    [Fact]
    public async Task ARowEqualToWhatTheCategoryFollows_LeavesItFollowing()
    {
        var seed = await SeedAsync();

        var outcome = await ImportAsync(Row(seed.LeafSlug, seed.Keys[0], ("NameEN", "Device"), ("SortOrder", "2"), ("Visible", "yes")));

        outcome.AssertCompleted();
        Assert.Equal(CatalogImportRowStatus.Duplicate, Result(outcome).Status);
        Assert.Empty(await ListAsync(seed.Leaf));
    }

    [Fact]
    public async Task ParentAndChildInOneFile_TheChildStartsFromTheParentsNewList_WhateverTheRowOrder()
    {
        var seed = await SeedAsync();

        (await ImportAsync(
            Row(seed.LeafSlug, seed.Keys[1], ("NameEN", "Area")),
            Row(seed.ChildSlug, seed.Keys[3], ("Operation", "Remove")))).AssertCompleted();

        Assert.Equal([$"{seed.Keys[0]} en=Device", $"{seed.Keys[1]} en=Area"], await ListAsync(seed.Leaf));
    }

    [Fact]
    public async Task Inherit_RemovesTheOwnList_AndASecondTimeChangesNothing()
    {
        var seed = await SeedAsync();

        var outcome = await ImportAsync(Row(seed.ChildSlug, "", ("Operation", "Inherit")));

        outcome.AssertCompleted();
        Assert.Empty(await ListAsync(seed.Child));
        Assert.Contains($"> Inherited from {seed.RootSlug}", Change(outcome, "FilterList"));
        var again = await ImportAsync(Row(seed.ChildSlug, "", ("Operation", "Inherit")));
        Assert.Equal(CatalogImportRowStatus.Duplicate, Result(again).Status);

        await using var db = Harness.NewContext();
        Assert.Equal("Imported", (await db.FilterListHistories.Where(h => h.CategoryId == seed.Child).SingleAsync()).Action);
    }

    // ---------- remove, exclude, replace ----------

    [Fact]
    public async Task Remove_DropsTheFilterFromTheList_AndExclude_HidesIt_WithoutTouchingTheFilterItself()
    {
        var seed = await SeedAsync();
        var around = await SnapshotAsync(seed, lists: false);

        var outcome = await ImportAsync(
            Row(seed.ChildSlug, seed.Keys[3], ("Operation", "Remove")),
            Row(seed.RootSlug, seed.Keys[2], ("Operation", "Exclude")));

        outcome.AssertCompleted();
        Assert.Equal(CatalogImportRowStatus.Removed, Result(outcome).Status);
        Assert.Equal(1, outcome.Report.RemovedCount);
        Assert.Equal("yes > no", Change(outcome, "Visible", 3));
        Assert.Equal([$"{seed.Keys[0]} en=Device"], await ListAsync(seed.Child));
        Assert.Equal($"{seed.Keys[2]} hidden en=Genre! ar=النوع when {seed.Keys[0]}=xbox", (await ListAsync(seed.Root))[0]);
        Assert.Equal(around, await SnapshotAsync(seed, lists: false));
    }

    [Fact]
    public async Task Replace_MakesTheRowsTheWholeList_AndNamesWhatGoes()
    {
        var seed = await SeedAsync();

        var outcome = await ImportAsync(
            Row(seed.RootSlug, seed.Keys[1], ("Operation", "Replace"), ("Visible", "yes")),
            Row(seed.RootSlug, seed.Keys[3], ("Operation", "Replace"), ("NameEN", "Play")));

        outcome.AssertCompleted();
        Assert.Equal([$"{seed.Keys[1]} en=Hidden one", $"{seed.Keys[3]} en=Play"], await ListAsync(seed.Root));
        var gone = outcome.Report.Rows.Where(r => r.Status == CatalogImportRowStatus.Removed).Select(r => r.Label).ToList();
        Assert.Equal(2, gone.Count);
        Assert.Contains(gone, l => l.Contains(seed.Keys[2]));
        Assert.Contains(gone, l => l.Contains(seed.Keys[0]));
    }

    [Theory]
    [InlineData("Remove")]
    [InlineData("Exclude")]
    public async Task RemovingAFilterThatIsNotOnTheList_ChangesNothing(string operation)
    {
        var seed = await SeedAsync();
        var before = await SnapshotAsync(seed);

        var outcome = await ImportAsync(Row(seed.ChildSlug, seed.Keys[1], ("Operation", operation)), Row(seed.LeafSlug, seed.Keys[1], ("Operation", operation)));

        outcome.AssertCompleted();
        Assert.All(outcome.Report.Rows, r => Assert.Equal(CatalogImportRowStatus.Duplicate, r.Status));
        Assert.Equal(before, await SnapshotAsync(seed));
    }

    // ---------- refusals: nothing of the file is saved ----------

    [Fact]
    public async Task OneBadRow_StopsTheWholeFile_EvenWhenPartialImportsAreAllowed()
    {
        var seed = await SeedAsync();
        var before = await SnapshotAsync(seed);

        var outcome = await Harness.ImportAsync(
            CatalogImportHarness.Sheet("Filter Lists", Row(seed.ChildSlug, seed.Keys[1]), Row("no-such-category", seed.Keys[1])),
            CatalogImportEntityType.FilterLists, allowPartial: true);

        AssertRefused(outcome, "no-such-category", 3);
        Assert.Equal(before, await SnapshotAsync(seed));
    }

    public static TheoryData<string, string> BadRows => new()
    {
        { "", "CategorySlug" },
        { "FilterKey=nothing-like-it", "nothing-like-it" },
        { "FilterKey=@region;Operation=Delete", "Operation" },
        { "FilterKey=@region;Visible=maybe", "Visible" },
        { "FilterKey=@region;SortOrder=first", "SortOrder" },
        { "FilterKey=@region;SortOrder=0", "SortOrder" },
        { "FilterKey=@region;Operation=Exclude;Visible=yes", "Exclude" },
        { "FilterKey=@region;ShowWhenFilter=@platform", "ShowWhenValues" },
        { "FilterKey=@region;ShowWhenValues=xbox", "ShowWhenFilter" },
        { "FilterKey=@region;ShowWhenFilter=@region;ShowWhenValues=xbox", "itself" },
        { "FilterKey=@region;ShowWhenFilter=@platform;ShowWhenValues=playstation", "playstation" },
        { "FilterKey=@region;ShowWhenFilter=@genre;ShowWhenValues=xbox", "not on this list" },
        { "FilterKey=@region;ShowWhenFilter=nope;ShowWhenValues=xbox", "nope" },
        { "FilterKey=@region;NameEN=LONG", "NameEN" },
        { "FilterKey=@region;ClearFields=Colour", "ClearFields" },
        { "FilterKey=@region;Operation=Inherit", "Inherit" },
        { "NameEN=Lost", "FilterKey" },
        { "Operation=Remove", "FilterKey" },
        { "Operation=Replace", "FilterKey" },
    };

    [Theory]
    [MemberData(nameof(BadRows))]
    public async Task ABadRow_IsRefusedWithItsReason(string cells, string message)
    {
        var seed = await SeedAsync();
        var before = await SnapshotAsync(seed);
        var row = cells.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(c => c.Split('=')).ToDictionary(
            c => c[0], c => c[1] == "LONG" ? new string('x', 500) : c[1].StartsWith('@') ? c[1][1..] + seed.Tag : c[1]);
        row["CategorySlug"] = cells.Length == 0 ? "" : seed.ChildSlug;
        row["NameAR"] = row.GetValueOrDefault("NameAR", cells.Length == 0 ? "x" : "");

        AssertRefused(await ImportAsync(row), message);

        Assert.Equal(before, await SnapshotAsync(seed));
    }

    [Fact]
    public async Task TheSameFilterTwice_AndMixedOperations_AreRefused()
    {
        var seed = await SeedAsync();

        AssertRefused(await ImportAsync(Row(seed.ChildSlug, seed.Keys[1]), Row(seed.ChildSlug, seed.Keys[1], ("NameEN", "x"))), "more than once", 3);
        AssertRefused(await ImportAsync(Row(seed.ChildSlug, seed.Keys[1], ("Operation", "Replace")), Row(seed.ChildSlug, seed.Keys[3], ("Operation", "Remove"))), "Replace", 3);
        AssertRefused(await ImportAsync(Row(seed.ChildSlug, "", ("Operation", "Inherit")), Row(seed.ChildSlug, seed.Keys[1])), "Inherit", 3);
    }

    [Fact]
    public async Task EmptyingAList_IsRefused_BecauseNoRowsMeansInherit()
    {
        var seed = await SeedAsync();

        var outcome = await ImportAsync(Row(seed.ChildSlug, seed.Keys[3], ("Operation", "Remove")), Row(seed.ChildSlug, seed.Keys[0], ("Operation", "Remove")));

        AssertRefused(outcome, "Inherit");
        Assert.Equal(2, (await ListAsync(seed.Child)).Length);
    }

    [Fact]
    public async Task RemovingOrHidingTheFilterAnotherOneWaitsFor_IsRefused()
    {
        var seed = await SeedAsync();

        AssertRefused(await ImportAsync(Row(seed.RootSlug, seed.Keys[0], ("Operation", "Remove"))), seed.Keys[2]);
        AssertRefused(await ImportAsync(Row(seed.RootSlug, seed.Keys[0], ("Visible", "no"))), seed.Keys[2]);
    }

    [Fact]
    public async Task ConditionsThatWaitForEachOther_AreRefused()
    {
        var seed = await SeedAsync();

        var outcome = await ImportAsync(Row(seed.RootSlug, seed.Keys[0], ("ShowWhenFilter", seed.Keys[2]), ("ShowWhenValues", "15")));

        AssertRefused(outcome, "each other");
    }

    [Fact]
    public async Task AListThatChangesBetweenPreviewAndImport_StopsIt()
    {
        var seed = await SeedAsync();

        var outcome = await Harness.ImportAsync(
            CatalogImportHarness.Sheet("Filter Lists", Row(seed.ChildSlug, seed.Keys[1])), CatalogImportEntityType.FilterLists,
            betweenPreviewAndRun: async () =>
            {
                await using var db = Harness.NewContext();
                db.Add(CategoryFacetSetting.Create(seed.Child, seed.Keys[2], null, null, 5, true));
                await db.SaveChangesAsync();
            });

        Assert.Equal(CatalogPackageJobStatus.Failed, outcome.Status);
        Assert.Contains("changed after this file was checked", outcome.Error);
    }

    // ---------- undo and the storefront ----------

    [Fact]
    public async Task AnImport_IsInTheHistory_AndCanBeUndone()
    {
        var seed = await SeedAsync();
        var lists = (await ListAsync(seed.Root), await ListAsync(seed.Child), await ListAsync(seed.Leaf));

        (await ImportAsync(
            Row(seed.RootSlug, seed.Keys[1], ("Operation", "Replace")),
            Row(seed.ChildSlug, "", ("Operation", "Inherit")),
            Row(seed.LeafSlug, seed.Keys[3], ("NameEN", "New")))).AssertCompleted();
        Assert.Single(await ListAsync(seed.Root));
        Assert.NotEmpty(await ListAsync(seed.Leaf));

        await UndoLastAsync();

        Assert.Equal(lists.Item1, await ListAsync(seed.Root));
        Assert.Equal(lists.Item2, await ListAsync(seed.Child));
        Assert.Equal(lists.Item3, await ListAsync(seed.Leaf));
    }

    [Fact]
    public async Task TheStorefront_ShowsTheImportedOrderNamesAndConditions()
    {
        var seed = await SeedAsync();
        await using (var db = Harness.NewContext())
        {
            foreach (var product in await db.Products.Where(p => p.CategoryId == seed.Leaf).ToListAsync())
            {
                foreach (var definition in await db.FilterDefinitions.Include(d => d.Values).Where(d => seed.Keys.Contains(d.Key)).ToListAsync())
                {
                    db.Add(ProductFilterValue.Create(product.Id, definition.Id, definition.Values.First(v => v.Value == "xbox").Id));
                }

                product.Activate();
            }

            await db.SaveChangesAsync();
        }

        (await ImportAsync(
            Row(seed.LeafSlug, seed.Keys[0], ("Operation", "Replace"), ("NameEN", "Console"), ("NameAR", "الجهاز")),
            Row(seed.LeafSlug, seed.Keys[2], ("Operation", "Replace"), ("NameEN", "Kind"), ("ShowWhenFilter", seed.Keys[0]), ("ShowWhenValues", "xbox")),
            Row(seed.LeafSlug, seed.Keys[3], ("Operation", "Replace")))).AssertCompleted();

        await using var read = Harness.NewContext();
        async Task<string[]> Facets(Dictionary<string, IReadOnlyList<string>>? selected) =>
            (await new GetProductFacetsQueryHandler(read).Handle(new GetProductFacetsQuery(null, seed.Leaf, selected), CancellationToken.None))
                .Value.Select(g => $"{g.Key}:{g.DisplayName}").ToArray();
        Assert.Equal([$"{seed.Keys[0]}:Console", $"{seed.Keys[3]}:Mode"], await Facets(null));
        Assert.Equal(
            [$"{seed.Keys[0]}:Console", $"{seed.Keys[2]}:Kind", $"{seed.Keys[3]}:Mode"],
            await Facets(new() { [seed.Keys[0]] = ["xbox"] }));
    }
}

/// <summary>The store default is one list for the whole database, so its tests have a database of their own.</summary>
public sealed class CatalogDefaultFilterListSheetTests(CatalogImportHarness harness) : FilterListSheetTestBase(harness), IClassFixture<CatalogImportHarness>
{
    [Fact]
    public async Task TheDefaultList_IsImportedExportedAndFollowed_AndTheFirstOneIsAnnounced()
    {
        var seed = await SeedAsync();
        Assert.Equal("Not set: every filter is shown", (await ExportAsync(Guid.Empty)).Single()["ListState"]);

        // Nothing is set: the default shows every filter, so taking one away has nothing to start from.
        AssertRefused(await ImportAsync(Row(Default, seed.Keys[1], ("Operation", "Exclude"))), "shows every filter");
        AssertRefused(await ImportAsync(Row(Default, "", ("Operation", "Inherit"))), "default");

        var outcome = await ImportAsync(Row(Default, seed.Keys[1], ("NameEN", "Region")), Row(Default, seed.Keys[0]));

        outcome.AssertCompleted();
        Assert.Equal([$"{seed.Keys[1]} en=Region", seed.Keys[0]], await ListAsync(CategoryFacetSetting.DefaultCategoryId));
        Assert.Contains(outcome.Report.Warnings, w => w.Contains("every filter", StringComparison.OrdinalIgnoreCase));

        // A category that follows the default says so, and one told to inherit goes back to it.
        (await ImportAsync(Row(seed.RootSlug, "", ("Operation", "Inherit")))).AssertCompleted();
        Assert.Equal("Inherited from (default)", (await ExportAsync(seed.Root)).Single()["ListState"]);

        var again = await ImportAsync(Row(Default, seed.Keys[0], ("Operation", "Remove")));
        Assert.Contains(again.Report.Warnings, w => w.Contains("follow", StringComparison.OrdinalIgnoreCase));
        Assert.Equal([$"{seed.Keys[1]} en=Region"], await ListAsync(CategoryFacetSetting.DefaultCategoryId));
    }
}
