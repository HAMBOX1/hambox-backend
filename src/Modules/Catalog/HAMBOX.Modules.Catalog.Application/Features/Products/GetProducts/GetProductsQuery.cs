using System;
using HAMBOX.Modules.Catalog.Application.Contracts;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.SharedKernel.Results;
using MediatR;

namespace HAMBOX.Modules.Catalog.Application.Features.Products.GetProducts;

/// <param name="Storefront">Show staff what a customer sees; customers always get that.</param>
/// <param name="CategoryIds">Storefront only: several categories at once, instead of <paramref name="CategoryId"/>.</param>
/// <param name="InStockOnly">Storefront only.</param>
/// <param name="Pinned">Storefront only: filters that came with a menu link (see <see cref="Storefront.StorefrontSelection"/>).</param>
/// <param name="Section">Storefront only: the tab the customer is on (see <see cref="Storefront.StorefrontSelection"/>).</param>
public record GetProductsQuery(
    int PageNumber,
    int PageSize,
    string? SearchTerm,
    ProductStatus? Status,
    Guid? CategoryId,
    ProductSortBy? SortBy,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? AttributeFilters = null,
    Guid? CollectionId = null,
    bool PendingMergeOnly = false,
    bool FavoritesOnly = false,
    decimal? MinPrice = null,
    decimal? MaxPrice = null,
    bool Storefront = false,
    IReadOnlyList<Guid>? CategoryIds = null,
    bool InStockOnly = false,
    string? Section = null,
    IReadOnlyList<string>? Pinned = null) : IRequest<Result<PagedResult<ProductDto>>>;
