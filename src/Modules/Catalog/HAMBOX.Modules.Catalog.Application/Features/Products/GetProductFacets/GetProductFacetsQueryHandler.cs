using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Contracts;
using HAMBOX.Modules.Catalog.Application.Features.Products.Storefront;
using HAMBOX.SharedKernel.Results;
using MediatR;

namespace HAMBOX.Modules.Catalog.Application.Features.Products.GetProductFacets;

/// <summary>The filters alone, for one category: the same rules as <see cref="StorefrontFilterPanel"/>.</summary>
internal sealed class GetProductFacetsQueryHandler(ICatalogDbContext db)
    : IRequestHandler<GetProductFacetsQuery, Result<IReadOnlyList<ProductFacetGroupDto>>>
{
    public async Task<Result<IReadOnlyList<ProductFacetGroupDto>>> Handle(GetProductFacetsQuery request, CancellationToken cancellationToken)
    {
        var selection = new StorefrontSelection(request.SearchTerm, request.CategoryId is { } id ? [id] : null, request.AttributeFilters);
        var context = await StorefrontFilterContext.CreateAsync(db, selection, null, cancellationToken);
        return Result.Success(await StorefrontFilterPanel.GroupsAsync(db, context, cancellationToken));
    }
}
