using HAMBOX.Modules.Catalog.Application.Features.ImportExport;
using HAMBOX.Modules.Catalog.Application.Features.ImportExport.ExportCatalog;
using HAMBOX.Modules.Catalog.Domain.Enums;

namespace HAMBOX.UnitTests.Catalog.ImportExport;

public sealed class ExportCatalogCommandTests
{
    private static bool IsValid(CatalogImportEntityType entityType) => new ExportCatalogCommandValidator().Validate(new ExportCatalogCommand(
        new CatalogExportScope(null, null, null, null, false, false), CatalogPackageFormat.Xlsx, new CatalogPackageOptions(), false, false, null, entityType)).IsValid;

    [Theory]
    [InlineData(CatalogImportEntityType.Categories, true)]
    [InlineData(CatalogImportEntityType.Collections, true)]
    [InlineData(CatalogImportEntityType.FullPackage, false)]
    [InlineData(CatalogImportEntityType.Pricing, false)]
    public void OnlyTheCategorySheets_AreExportedWithoutChoosingProducts(CatalogImportEntityType entityType, bool valid) =>
        Assert.Equal(valid, IsValid(entityType));
}
