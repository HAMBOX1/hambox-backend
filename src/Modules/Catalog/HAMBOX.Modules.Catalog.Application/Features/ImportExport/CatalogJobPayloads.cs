using HAMBOX.Modules.Catalog.Domain.Enums;

namespace HAMBOX.Modules.Catalog.Application.Features.ImportExport;

/// <summary>Enqueued by <c>ExportCatalogCommandHandler</c>, consumed by the Infrastructure job handler.</summary>
public sealed record ExportCatalogJobPayload(
    Guid PackageJobId,
    IReadOnlyList<Guid> ProductIds,
    CatalogPackageFormat Format,
    CatalogPackageOptions Options,
    bool EncryptCodes,
    bool PasswordProtectPackage,
    string? PackagePassword,
    CatalogImportEntityType EntityType = CatalogImportEntityType.FullPackage,
    IReadOnlyList<Guid>? RecordIds = null);

/// <summary>Enqueued by <c>ExecuteCatalogImportCommandHandler</c>, consumed by the Infrastructure job handler.</summary>
/// <param name="AllowCosts">Whether whoever started it may see costs: the job itself runs as nobody.</param>
/// <param name="Language">The language of whoever started it, for what the result says; null (an older job) is English.</param>
public sealed record ExecuteCatalogImportJobPayload(
    Guid PackageJobId,
    CatalogDuplicateStrategy Strategy,
    CatalogPackageOptions Options,
    string? PackagePassword,
    CatalogSkuStrategy SkuStrategy = CatalogSkuStrategy.UseImportedSku,
    IReadOnlyList<CatalogImportCorrection>? Corrections = null,
    IReadOnlyList<CatalogImportRowOverride>? RowOverrides = null,
    bool AllowPartial = false,
    CatalogImportMode Mode = CatalogImportMode.Upsert,
    string? ExpectedFingerprint = null,
    bool AllowCosts = false,
    string? Language = null);
