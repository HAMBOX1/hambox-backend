using HAMBOX.Application.Fulfillment;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.SharedKernel.Results;
using MediatR;

namespace HAMBOX.Modules.Catalog.Application.Features.Products.Storefront;

/// <summary>Everything the store's filter panel shows for a selection: the filters, the categories, the price range and the number of results.</summary>
public sealed record GetStorefrontFilterPanelQuery(StorefrontSelection Selection) : IRequest<Result<StorefrontFilterPanelDto>>;

internal sealed class GetStorefrontFilterPanelQueryHandler(ICatalogDbContext db, IInventoryEngine inventory, IFulfillmentRouter router)
    : IRequestHandler<GetStorefrontFilterPanelQuery, Result<StorefrontFilterPanelDto>>
{
    public async Task<Result<StorefrontFilterPanelDto>> Handle(GetStorefrontFilterPanelQuery request, CancellationToken cancellationToken)
    {
        var context = await StorefrontFilterContext.CreateAsync(
            db, request.Selection, (products, token) => PurchasableVariants.FindAsync(db, inventory, router, products, token), cancellationToken);
        return Result.Success(await StorefrontFilterPanel.BuildAsync(db, context, cancellationToken));
    }
}
