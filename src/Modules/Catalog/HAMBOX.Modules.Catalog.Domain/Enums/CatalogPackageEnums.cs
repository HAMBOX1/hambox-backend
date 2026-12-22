namespace HAMBOX.Modules.Catalog.Domain.Enums;

public enum CatalogPackageDirection
{
    Export = 0,
    Import = 1,
}

/// <summary>
/// The three supported wire formats. <see cref="Hambox"/> carries the full relational catalog
/// graph in one file; <see cref="Xlsx"/>/<see cref="Csv"/> always describe exactly one
/// <see cref="CatalogImportEntityType"/> at a time (see the Products/Categories/Inventory/Codes
/// templates).
/// </summary>
public enum CatalogPackageFormat
{
    Hambox = 0,
    Xlsx = 1,
    Csv = 2,
}

public enum CatalogPackageJobStatus
{
    Uploaded = 0,
    Queued = 1,
    Processing = 2,
    Completed = 3,
    Failed = 4,
}

/// <summary>
/// Which slice of the catalog an xlsx/csv upload describes. Meaningless for
/// <see cref="CatalogPackageFormat.Hambox"/>, which always carries every entity type at once
/// (<see cref="FullPackage"/>).
/// </summary>
public enum CatalogImportEntityType
{
    FullPackage = 0,
    Products = 1,
    Categories = 2,
    Inventory = 3,
    Codes = 4,
    Collections = 5,
    Pricing = 6,
    FilterLists = 7,
}

public enum CatalogDuplicateStrategy
{
    Skip = 0,
    Update = 1,
    Merge = 2,
    Rename = 3,
}

public enum CatalogImportRowStatus
{
    New = 0,
    Updated = 1,
    Duplicate = 2,
    Invalid = 3,
    Move = 4,
    Replace = 5,
    Skip = 6,

    /// <summary>Taken off a filter list; the filter itself is never deleted.</summary>
    Removed = 7,
}

/// <summary>What an import may do as a whole: create and update, only create, or only update what already exists.</summary>
public enum CatalogImportMode
{
    Upsert = 0,
    CreateOnly = 1,
    UpdateOnly = 2,
}

public enum CatalogImportOperation
{
    Auto = 0,
    Create = 1,
    Update = 2,
    Move = 3,
    Replace = 4,
    Skip = 5,
}

/// <summary>
/// How a variant row's SKU is decided when a Products import runs. <see cref="UseImportedSku"/>
/// (default) requires the file to supply one, exactly as today. <see cref="AutoGenerate"/> ignores
/// any value the file supplies and always generates one at Execute time via
/// <c>VariantCombinationHelper.BuildSku</c>. <see cref="GenerateMissingOnly"/> uses the file's SKU
/// when present and generates one only for blank cells.
/// </summary>
public enum CatalogSkuStrategy
{
    UseImportedSku = 0,
    AutoGenerate = 1,
    GenerateMissingOnly = 2,
}
