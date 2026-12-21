using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.SharedKernel.Results;
using MediatR;

namespace HAMBOX.Modules.Catalog.Application.Features.ImportExport.ExecuteCatalogImport;

public sealed record ExecuteCatalogImportCommand(
    Guid UploadId,
    CatalogDuplicateStrategy Strategy,
    CatalogPackageOptions Options,
    string? PackagePassword,
    CatalogSkuStrategy SkuStrategy = CatalogSkuStrategy.UseImportedSku,
    IReadOnlyList<CatalogImportCorrection>? Corrections = null,
    IReadOnlyList<CatalogImportRowOverride>? RowOverrides = null,
    bool AllowPartial = false,
    CatalogImportMode Mode = CatalogImportMode.Upsert,
    string? ExpectedFingerprint = null) : IRequest<Result<Guid>>;
