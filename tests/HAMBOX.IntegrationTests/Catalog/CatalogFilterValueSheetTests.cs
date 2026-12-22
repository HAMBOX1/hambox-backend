using System.Diagnostics;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.Filters;
using HAMBOX.Modules.Catalog.Application.Features.History;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Catalog.Infrastructure.Packaging;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace HAMBOX.IntegrationTests.Catalog;

/// <summary>The sheet of products' and variants' filter values, on a real database: undo in Change History, and a full-size catalog.</summary>
public sealed class CatalogFilterValueSheetTests(CatalogImportHarness harness, ITestOutputHelper output) : IClassFixture<CatalogImportHarness>
{
    private async Task<FilterImportPreviewDto> ImportAsync(FilterSheet sheet, bool apply, string? fingerprint = null, FilterAssignMode mode = FilterAssignMode.Merge)
    {
        await using var db = harness.NewContext();
        return (await new ImportProductFiltersCommandHandler(db, new CatalogImportHarness.Admin()).Handle(
            new ImportProductFiltersCommand(sheet, "s.xlsx", Guid.NewGuid().ToString("N"), mode, AllowNewValues: true, apply, fingerprint), CancellationToken.None)).Value;
    }

    private async Task<FilterSheet> ExportAsync(Guid category)
    {
        await using var db = harness.NewContext();
        return (await new ExportProductFiltersQueryHandler(db).Handle(new ExportProductFiltersQuery(category, null, false), CancellationToken.None)).Value;
    }

    private static string Text(FilterSheet sheet) => string.Join("\n", sheet.Rows.Select(r => string.Join("|", r)));

    private async Task<(Guid Category, string Key)> SeedAsync(int products, int variantsEach)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var db = harness.NewContext();
        var category = Category.Create("ف", $"F {tag}", $"f-{tag}");
        var filter = FilterDefinition.Create($"mode-{tag}", $"Mode {tag}", null);
        db.AddRange(category, filter, FilterValue.Create(filter.Id, "solo", "Solo", null, 0), FilterValue.Create(filter.Id, "team", "Team", null, 1));
        for (var p = 0; p < products; p++)
        {
            var product = Product.Create("م", $"P {tag} {p:D5}", "d", "d", 5m, category.Id);
            db.Add(product);
            db.AddRange(Enumerable.Range(0, variantsEach).Select(v => ProductVariant.Create(product.Id, $"FV-{tag}-{p}-{v}")));
        }

        await db.SaveChangesAsync();
        return (category.Id, filter.Key);
    }

    private static FilterSheet Fill(FilterSheet sheet, string key, Func<int, string> value)
    {
        var column = sheet.Header.ToList().IndexOf(key);
        return new(sheet.Header, sheet.Rows.Select((r, i) => (IReadOnlyList<string>)r.Select((c, n) => n == column ? value(i) : c).ToList()).ToList());
    }

    [Fact]
    public async Task VariantsValues_AreImported_AndUndoneFromChangeHistory()
    {
        var (category, key) = await SeedAsync(1, 3);
        var before = await ExportAsync(category);
        string[] cells = ["solo", "team", "(none)", ""];

        var sheet = Fill(before, key, i => cells[i]);
        var preview = await ImportAsync(sheet, apply: false);
        Assert.Equal(Text(before), Text(await ExportAsync(category)));
        var applied = await ImportAsync(sheet, apply: true, preview.Fingerprint);

        Assert.True(applied.Applied, string.Join(" ", applied.Errors.Select(e => e.Message)));
        Assert.Equal((1, 2), (applied.ProductsToChange, applied.VariantsToChange));
        var column = before.Header.ToList().IndexOf(key);
        Assert.Equal(["solo", "solo|team", "(none)", ""], (await ExportAsync(category)).Rows.Select(r => r[column]));

        Guid operation;
        await using (var db = harness.NewContext())
        {
            operation = (await db.CatalogOperations.OrderByDescending(o => o.OccurredOnUtc).FirstAsync()).Id;
        }

        await harness.RestoreAsync(new CatalogRestoreRequest(operation));
        Assert.Equal(Text(before), Text(await ExportAsync(category)));
        Assert.True((await ImportAsync(sheet, apply: true)).Applied); // undone, so it may be applied again
    }

    [Fact]
    public async Task ALibrarySheet_IsUndoneFromChangeHistory()
    {
        var (_, key) = await SeedAsync(0, 0);
        async Task<string> LibraryAsync()
        {
            await using var db = harness.NewContext();
            return Text((await new ExportFilterDefinitionsQueryHandler(db).Handle(new ExportFilterDefinitionsQuery(), CancellationToken.None)).Value);
        }

        var before = await LibraryAsync();
        await using (var db = harness.NewContext())
        {
            var result = (await new ImportFilterDefinitionsCommandHandler(db, new CatalogImportHarness.Admin()).Handle(new ImportFilterDefinitionsCommand(
                new FilterSheet(["FilterKey", "FilterName", "MultiSelect", "ValueKey", "ValueLabel", "ValueActive"],
                    [[key, "Renamed", "no", "solo", "Alone", "no"], [key, "", "", "duo", "Duo", ""], [$"{key}-b", "Second", "", "x", "X", ""]]),
                "l.xlsx", "h", true), CancellationToken.None)).Value;
            Assert.True(result.Applied, string.Join(" ", result.Errors.Select(e => e.Message)));
        }

        Assert.NotEqual(before, await LibraryAsync());
        await using (var db = harness.NewContext())
        {
            await harness.RestoreAsync(new CatalogRestoreRequest((await db.CatalogOperations.OrderByDescending(o => o.OccurredOnUtc).FirstAsync()).Id));
        }

        Assert.Equal(before, await LibraryAsync());
    }

    [Fact]
    public async Task AFullSizeCatalog_FitsInsideAWebRequest()
    {
        var (category, key) = await SeedAsync(2_500, 3);
        var codec = new FilterSheetCodec();
        async Task<T> TimedAsync<T>(string what, Func<Task<T>> run)
        {
            var watch = Stopwatch.StartNew();
            var result = await run();
            output.WriteLine($"{what}: {watch.Elapsed.TotalSeconds:F1}s");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(45), $"{what} took {watch.Elapsed}");
            return result;
        }

        var file = await TimedAsync("export", async () => codec.Write(await ExportAsync(category), "xlsx"));
        var sheet = Fill(codec.Read(new MemoryStream(file), "a.xlsx"), key, i => i % 2 == 0 ? "solo" : "team");
        Assert.Equal(10_000, sheet.Rows.Count);

        var preview = await TimedAsync("preview", () => ImportAsync(codec.Read(new MemoryStream(codec.Write(sheet, "xlsx")), "a.xlsx"), false, mode: FilterAssignMode.Replace));
        var applied = await TimedAsync("apply", () => ImportAsync(sheet, true, preview.Fingerprint, FilterAssignMode.Replace));

        Assert.True(applied.Applied);
        Assert.Equal((2_500, 7_500, 10_000), (applied.ProductsToChange, applied.VariantsToChange, applied.TotalChanges));
        await using var db = harness.NewContext();
        await TimedAsync("undo", () => new UndoFilterImportCommandHandler(db).Handle(new UndoFilterImportCommand(applied.LogId!.Value), CancellationToken.None));
        Assert.Equal(string.Empty, string.Concat((await ExportAsync(category)).Rows.Select(r => r[sheet.Header.ToList().IndexOf(key)])));
    }
}
