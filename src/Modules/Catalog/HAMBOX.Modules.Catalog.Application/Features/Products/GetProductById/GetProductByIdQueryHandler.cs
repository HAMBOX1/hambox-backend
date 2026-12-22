using HAMBOX.Application.Abstractions;
using HAMBOX.Application.Membership;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Contracts;
using HAMBOX.Modules.Catalog.Application.Errors;
using HAMBOX.Modules.Catalog.Application.Services;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Application.Features.Products.GetProductById;

internal sealed class GetProductByIdQueryHandler : IRequestHandler<GetProductByIdQuery, Result<ProductDto>>
{
    private readonly ICatalogDbContext _dbContext;
    private readonly ICurrentUserService _currentUser;
    private readonly ICurrentUserPermissions _permissions;
    private readonly IMembershipAccessProvider _membershipAccess;

    public GetProductByIdQueryHandler(
        ICatalogDbContext dbContext,
        ICurrentUserService currentUser,
        ICurrentUserPermissions permissions,
        IMembershipAccessProvider membershipAccess)
    {
        _dbContext = dbContext;
        _currentUser = currentUser;
        _permissions = permissions;
        _membershipAccess = membershipAccess;
    }

    public async Task<Result<ProductDto>> Handle(GetProductByIdQuery request, CancellationToken cancellationToken)
    {
        var product = await LoadAsync(request.Id, cancellationToken);

        // Its variants were moved to another product: customers with an old link are taken there. The admin still opens the empty one.
        if (product?.MovedToProductId is { } movedTo && !_permissions.Has(CatalogPermissions.ProductsView)
            && !await _dbContext.ProductVariants.AnyAsync(v => v.ProductId == product.Id && !v.IsDeleted, cancellationToken))
        {
            product = await LoadAsync(movedTo, cancellationToken) is { Status: ProductStatus.Active } target ? target : product;
        }

        // Non-active products are admin-only; answer exactly like a missing product so their existence isn't revealed.
        if (product is null || (!_permissions.Has(CatalogPermissions.ProductsView) && product.Status != ProductStatus.Active))
        {
            return Result.Failure<ProductDto>(CatalogErrors.ProductNotFound);
        }

        var category = await _dbContext.Categories
            .AsNoTracking()
            .Where(c => c.Id == product.CategoryId)
            .Select(c => new { c.NameEn, c.NameAr, c.ImageUrl, c.EffectiveImageUrl, c.DescriptionHtml })
            .FirstOrDefaultAsync(cancellationToken);

        var productAccess = await _membershipAccess.GetProductAccessAsync(_currentUser.UserId, product.Id, cancellationToken);
        var canPurchase = productAccess.HasAccess && IsReleasedFor(product.PublicReleaseOnUtc,
            await _membershipAccess.GetAccessInfoAsync(_currentUser.UserId, cancellationToken));

        return Result.Success(CatalogMapper.ToProductDto(
            product,
            category?.NameEn ?? string.Empty,
            category?.NameAr ?? string.Empty,
            includeImages: true,
            categoryOwnImageUrl: category?.ImageUrl,
            categoryEffectiveImageUrl: category?.EffectiveImageUrl,
            isMembersOnly: productAccess.IsRestricted,
            canPurchase: canPurchase,
            requiredPlanNames: productAccess.RequiredPlanNames,
            isAdminContext: _permissions.Has(CatalogPermissions.ProductsView),
            categoryDescriptionHtml: category?.DescriptionHtml));
    }

    private Task<Product?> LoadAsync(Guid id, CancellationToken cancellationToken) => _dbContext.Products
        .AsNoTracking()
        .Include(entry => entry.Images)
        .Include(entry => entry.AdditionalCategories)
        .Include(entry => entry.Collections)
        .FirstOrDefaultAsync(entry => entry.Id == id, cancellationToken);

    internal static bool IsReleasedFor(DateTime? publicReleaseOnUtc, MembershipAccessInfo access)
    {
        if (publicReleaseOnUtc is not DateTime releaseOnUtc || releaseOnUtc <= DateTime.UtcNow)
        {
            return true;
        }

        return DateTime.UtcNow >= releaseOnUtc.AddDays(-access.EarlyAccessDays);
    }
}
