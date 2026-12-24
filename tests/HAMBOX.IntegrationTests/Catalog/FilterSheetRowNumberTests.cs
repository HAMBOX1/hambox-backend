using ClosedXML.Excel;
using HAMBOX.Modules.Catalog.Application.Features.Filters;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Catalog.Infrastructure.Packaging;
using System.Text;

namespace HAMBOX.IntegrationTests.Catalog;

/// <summary>A message about a row names the row the admin sees in Excel, blank rows above it included.</summary>
public sealed class FilterSheetRowNumberTests(CatalogImportHarness harness) : IClassFixture<CatalogImportHarness>
{
    private static MemoryStream Excel(params string?[][] rows)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("Filters");
        for (var r = 0; r < rows.Length; r++)
        {
            for (var c = 0; c < rows[r].Length; c++)
            {
                sheet.Cell(r + 1, c + 1).Value = rows[r][c] ?? string.Empty;
            }
        }

        var stream = new MemoryStream();
        workbook.SaveAs(stream);
        stream.Position = 0;
        return stream;
    }

    private static MemoryStream Csv(params string?[][] rows) => new(Encoding.UTF8.GetBytes(string.Join("\n", rows.Select(r => string.Join(",", r)))));

    [Theory]
    [InlineData("s.xlsx")]
    [InlineData("s.csv")]
    public async Task ProductValues_NameTheRowInTheFile(string fileName)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var db = harness.NewContext();
        var category = Category.Create("ف", $"R {tag}", $"r-{tag}");
        var filter = FilterDefinition.Create($"row-{tag}", $"Row {tag}", null);
        Product bad = Product.Create("م", $"Bad {tag}", "d", "d", 5m, category.Id), good = Product.Create("م", $"Good {tag}", "d", "d", 5m, category.Id);
        db.AddRange(category, filter, FilterValue.Create(filter.Id, "solo", "Solo", null, 0), bad, good);
        await db.SaveChangesAsync();

        string?[][] rows = [["ProductId", filter.Key], ["", ""], ["", ""], [bad.Id.ToString(), "nonsense"], ["", ""], [good.Id.ToString(), ""]];
        var sheet = new FilterSheetCodec().Read(fileName.EndsWith("csv") ? Csv(rows) : Excel(rows), fileName);
        var preview = (await new ImportProductFiltersCommandHandler(db, new CatalogImportHarness.Admin()).Handle(
            new ImportProductFiltersCommand(sheet, fileName, tag, FilterAssignMode.Merge, AllowNewValues: false, Apply: false, null), CancellationToken.None)).Value;

        Assert.Equal([4], preview.Errors.Select(e => e.Row));
        Assert.Equal((2, 1), (preview.TotalRows, preview.UnchangedRows));
    }

    [Fact]
    public async Task Definitions_NameTheRowInTheFile()
    {
        await using var db = harness.NewContext();
        var sheet = new FilterSheetCodec().Read(Excel(["FilterKey", "FilterName", "MultiSelect"], ["", "", ""], ["", "", ""], [$"d-{Guid.NewGuid():N}"[..12], "New one", "perhaps"]), "s.xlsx");
        var preview = (await new ImportFilterDefinitionsCommandHandler(db, new CatalogImportHarness.Admin()).Handle(
            new ImportFilterDefinitionsCommand(sheet, "s.xlsx", "h", Apply: false, null), CancellationToken.None)).Value;

        Assert.Equal([4], preview.Errors.Select(e => e.Row).Distinct());
    }
}
