using System.Globalization;
using HAMBOX.Modules.Catalog.Application.Features.ImportExport;
using HAMBOX.Modules.Catalog.Application.Features.ImportExport.GetCatalogPackageDownload;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Packaging;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Catalog.Infrastructure.Packaging;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.IntegrationTests.Catalog;

/// <summary>After an import the admin can read, for every row of the file, what became of it and what it is called in the catalog now.</summary>
public sealed class CatalogImportRowResultTests(CatalogImportHarness harness) : IClassFixture<CatalogImportHarness>
{
    private static Dictionary<string, string> Cells(params (string Header, string Value)[] cells) => cells.ToDictionary(c => c.Header, c => c.Value);

    private async Task<(string Tag, Product One, Product Two, ProductVariant Variant)> SeedAsync()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = harness.NewContext();
        var category = Category.Create("ف", $"Cat {tag}", $"cat-{tag.ToLowerInvariant()}");
        var one = Product.Create("م", $"One {tag}", "و", "d", 10m, category.Id);
        one.SetParentSku($"ONE-{tag}");
        var two = Product.Create("م", $"Two {tag}", "و", "d", 10m, category.Id);
        two.SetParentSku($"TWO-{tag}");
        var variant = ProductVariant.Create(one.Id, $"V-{tag}", priceOverride: 5m);
        variant.Activate();
        db.AddRange(category, one, two, variant);
        await db.SaveChangesAsync();
        return (tag, one, two, variant);
    }

    [Fact]
    public async Task EveryRow_SaysWhatBecameOfIt_AndWhatTheRecordIsCalledNow()
    {
        var (tag, one, two, variant) = await SeedAsync();

        var outcome = await harness.ImportAsync(
            CatalogImportHarness.ProductSheet(
                Cells(("SKU", one.ParentSku!), ("RecordType", "Parent"), ("SortOrder", "9")),
                Cells(("SKU", two.ParentSku!), ("RecordType", "Parent")),
                Cells(("RecordType", "Parent"), ("NameEN", $"No code {tag}")),
                Cells(("SKU", $"BAD-{tag}"), ("RecordType", "Parent"), ("NameEN", $"Bad {tag}"), ("PrimaryCategory", "nowhere")),
                Cells(("SKU", variant.Sku), ("RecordType", "Variant"), ("ParentSKU", two.ParentSku!), ("Operation", "Move")),
                Cells(("SKU", $"NEW-{tag}"), ("RecordType", "Variant"), ("ParentSKU", one.ParentSku!))),
            allowPartial: true);

        Assert.True(outcome.Status == CatalogPackageJobStatus.Completed && outcome.Summary!.FailedCount == 1, outcome.Describe());
        await using var db = harness.NewContext();
        var unnamed = await db.Products.AsNoTracking().SingleAsync(p => p.NameEn == $"No code {tag}");
        Assert.Equal(
            [
                (2, "Product", CatalogImportOutcome.Updated, one.ParentSku, one.Id),
                (3, "Product", CatalogImportOutcome.Unchanged, two.ParentSku, two.Id),
                (4, "Product", CatalogImportOutcome.Created, unnamed.ParentSku ?? CatalogProductLookup.ShortCode(unnamed.Id), unnamed.Id),
                (5, "Product", CatalogImportOutcome.Failed, null, null),
                (6, "Variant", CatalogImportOutcome.Moved, variant.Sku, two.Id),
                (7, "Variant", CatalogImportOutcome.Created, $"NEW-{tag}", one.Id),
            ],
            outcome.Rows.Where(r => r.RowNumber > 0).OrderBy(r => r.RowNumber).Select(r => (r.RowNumber, r.EntityType, r.Outcome, r.Reference, r.ProductId)));
        Assert.Contains("nowhere", Assert.Single(outcome.Rows, r => r.Outcome == CatalogImportOutcome.Failed).Messages.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheResult_IsReadAPageAtATime_AndDownloadedInTheAdminsLanguage()
    {
        var (tag, one, _, _) = await SeedAsync();
        var outcome = await harness.ImportAsync(
            CatalogImportHarness.ProductSheet(
            [
                Cells(("SKU", one.ParentSku!), ("RecordType", "Parent"), ("SortOrder", "9")),
                .. Enumerable.Range(1, 5).Select(i => Cells(("SKU", $"N{i}-{tag}"), ("RecordType", "Parent"), ("NameEN", $"N{i} {tag}"))),
            ]));
        outcome.AssertCompleted();
        await using var db = harness.NewContext();

        var page = (await new GetCatalogImportRowsQueryHandler(db, harness.Files).Handle(new(outcome.JobId, CatalogImportOutcome.Created, 2, 2), CancellationToken.None)).Value;

        Assert.Equal((5, 2), (page.TotalCount, page.Items.Count));
        Assert.Equal([$"N3-{tag}", $"N4-{tag}"], page.Items.Select(r => r.Reference));
        Assert.Equal((1, 5), (page.Counts["Updated"], page.Counts["Created"]));

        using (CatalogImportHarness.Speaking("ar"))
        {
            var codec = new FilterSheetCodec();
            var file = (await new GetCatalogPackageDownloadQueryHandler(db, harness.Files, codec).Handle(new(outcome.JobId), CancellationToken.None)).Value;
            var sheet = codec.Read(new MemoryStream(file.Content), file.FileName);
            Assert.Equal("import-result.xlsx", file.FileName);
            Assert.Equal("الصف", sheet.Header[0]);
            Assert.Equal(["2", "منتج", one.ParentSku!, "تم التحديث", one.ParentSku!, ""], sheet.Rows[0]);
            Assert.Equal(6, sheet.Rows.Count);
        }
    }

    [Fact]
    public async Task AnImportFromBeforeResultsWereKept_HasNoRows_AndIsNotAnError()
    {
        await using var db = harness.NewContext();
        var job = CatalogPackageJob.CreateUpload(CatalogPackageFormat.Xlsx, CatalogImportEntityType.Products, "old", "old.xlsx", 1);
        job.MarkCompleted(null, null, "{}");
        db.CatalogPackageJobs.Add(job);
        await db.SaveChangesAsync();

        var page = (await new GetCatalogImportRowsQueryHandler(db, harness.Files).Handle(new(job.Id, null, 1, 50), CancellationToken.None)).Value;

        Assert.Equal((0, 0), (page.TotalCount, page.Counts.Count));
    }

    [Fact]
    public async Task ARefusedImport_LeavesNoResultFileBehind()
    {
        var before = harness.StoredResults;

        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(Cells(("RecordType", "Parent"), ("NameEN", "x"), ("PrimaryCategory", "nowhere"))));

        Assert.Equal(CatalogPackageJobStatus.Failed, outcome.Status);
        Assert.Equal(before, harness.StoredResults);
    }

    [Fact]
    public async Task ACode_IsNeverWrittenWholeInTheResult()
    {
        var (tag, _, _, variant) = await SeedAsync();
        var code = $"SECRET-{tag}-9999";

        var outcome = await harness.ImportAsync(
            CatalogImportHarness.Sheet("Codes", Cells(("VariantSku", variant.Sku), ("Code", code))), CatalogImportEntityType.Codes);

        outcome.AssertCompleted();
        Assert.Equal((CatalogImportOutcome.Created, variant.Sku), outcome.Rows.Select(r => (r.Outcome, r.Reference!)).Single());
        Assert.DoesNotContain(code, System.Text.Json.JsonSerializer.Serialize(outcome.Rows), StringComparison.Ordinal);
    }
}
