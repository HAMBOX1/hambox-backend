namespace HAMBOX.Modules.Suppliers.Application.Contracts;

/// <summary>One product at one supplier. <see cref="PriceBasis"/> is "Cost", "Listed" or "FaceValue": only a "Cost" is known to be what we pay.</summary>
public sealed record SupplierOfferDto(
    Guid SupplierId,
    string SupplierName,
    string ExternalProductId,
    string Name,
    string? BrandName,
    string PriceBasis,
    decimal? Price,
    /// <summary>Set when the price or card value is a range.</summary>
    decimal? MaxPrice,
    string Currency,
    /// <summary>The price in the store's base currency. Null for a face value (it is not a price) or a currency with no rate.</summary>
    decimal? PriceInBase,
    bool Available,
    string? ImageUrl,
    /// <summary>False when the supplier is switched off here: it is searched, but the store neither sells nor buys from it.</summary>
    bool SupplierEnabled = true);

/// <summary><see cref="Status"/> is "Ok", "Failed" (did not answer) or "NotReady" (its login details are missing).</summary>
public sealed record SupplierSearchStatusDto(Guid SupplierId, string SupplierName, string Status, int Count, bool MayHaveMore, string? Message);

public sealed record SupplierPriceSearchDto(string BaseCurrency, IReadOnlyList<SupplierOfferDto> Items, IReadOnlyList<SupplierSearchStatusDto> Suppliers);

public sealed record SupplierSheetNameDto(int Row, string Name);

public sealed record SupplierSheetNamesDto(IReadOnlyList<SupplierSheetNameDto> Rows, int Repeated, int Empty);

/// <summary><see cref="Status"/> is "Found", "Review" (only near names) or "NotFound". <see cref="Best"/> is set only for "Found".</summary>
public sealed record SupplierSheetMatchDto(
    string Name, string Status, SupplierOfferDto? Best, IReadOnlyList<SupplierOfferDto> Others, IReadOnlyList<string> NotAnswered);
