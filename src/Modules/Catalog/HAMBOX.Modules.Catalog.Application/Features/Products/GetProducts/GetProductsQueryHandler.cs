using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HAMBOX.Application.Abstractions;
using HAMBOX.Application.Fulfillment;
using HAMBOX.Application.Membership;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Contracts;
using HAMBOX.Modules.Catalog.Application.Features.Products.GetProductById;
using HAMBOX.Modules.Catalog.Application.Features.Products.Storefront;
using HAMBOX.Modules.Catalog.Application.Services;
using HAMBOX.Modules.Catalog.Domain.Analytics;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HAMBOX.Modules.Catalog.Application.Features.Products.GetProducts;

internal sealed class GetProductsQueryHandler : IRequestHandler<GetProductsQuery, Result<PagedResult<ProductDto>>>
{
    private readonly ICatalogDbContext _dbContext;
    private readonly ICurrentUserService _currentUser;
    private readonly ICurrentUserPermissions _permissions;
    private readonly IMembershipAccessProvider _membershipAccess;
    private readonly IFulfillmentRouter _fulfillmentRouter;
    private readonly IInventoryEngine _inventoryEngine;
    private readonly ILogger<GetProductsQueryHandler> _logger;

    public GetProductsQueryHandler(
        ICatalogDbContext dbContext,
        ICurrentUserService currentUser,
        ICurrentUserPermissions permissions,
        IMembershipAccessProvider membershipAccess,
        IFulfillmentRouter fulfillmentRouter,
        IInventoryEngine inventoryEngine,
        ILogger<GetProductsQueryHandler> logger)
    {
        _dbContext = dbContext;
        _currentUser = currentUser;
        _permissions = permissions;
        _membershipAccess = membershipAccess;
        _fulfillmentRouter = fulfillmentRouter;
        _inventoryEngine = inventoryEngine;
        _logger = logger;
    }

    public async Task<Result<PagedResult<ProductDto>>> Handle(GetProductsQuery request, CancellationToken cancellationToken)
    {
        // The list endpoint is AllowAnonymous for the storefront, so an anonymous caller must never
        // be able to see parked duplicates via this flag — only honor it in an admin context.
        var pendingMergeOnly = request.PendingMergeOnly && IsStaff;

        // Drafts, inactive and archived products are admin-only: customers, and staff looking at the store, only get what is on sale,
        // by the same rules as the filter panel. The admin list keeps the exact category and any status.
        IQueryable<Product> query;
        StorefrontFilterContext? storefront = null;
        if (!IsStaff || request.Storefront)
        {
            var selection = new StorefrontSelection(
                request.SearchTerm,
                request.CategoryIds is { Count: > 0 } several ? several : request.CategoryId is { } one ? [one] : null,
                request.AttributeFilters, request.MinPrice, request.MaxPrice, request.InStockOnly, request.Section, request.Pinned);
            storefront = await StorefrontFilterContext.CreateAsync(
                _dbContext, selection,
                (products, token) => PurchasableVariants.FindAsync(_dbContext, _inventoryEngine, _fulfillmentRouter, products, token),
                cancellationToken);
            query = storefront.Products();
            if (request.CollectionId is { } collection)
            {
                // A home page section can list a collection's products.
                query = ProductQueryFilters.ApplyBaseFilters(query, null, null, null, collection, db: _dbContext);
            }
        }
        else
        {
            query = ProductQueryFilters.ApplyBaseFilters(
                _dbContext.Products.AsNoTracking(),
                request.SearchTerm,
                request.CategoryId,
                request.Status,
                request.CollectionId,
                includePendingMerge: pendingMergeOnly,
                db: _dbContext);

            if (pendingMergeOnly)
            {
                query = query.Where(p => p.PendingMergeIntoProductId != null);
            }

            // Favorites are a personal admin bookmark, never a storefront concept.
            if (request.FavoritesOnly)
            {
                query = query.Where(p => p.IsFavorite);
            }

            query = (await ProductOffers.ResolveAsync(
                _dbContext, new OfferFilter(request.AttributeFilters, request.MinPrice, request.MaxPrice), cancellationToken)).Apply(query);
        }

        // Sorting by cost, margin or stock would leak supplier economics through the ordering alone, so those
        // keys are admin-only; everyone else falls back to the default order.
        var sortBy = request.SortBy;
        if ((IsCostSort(sortBy) && !CanViewCosts) || (IsStockSort(sortBy) && !IsStaff))
        {
            sortBy = null;
        }

        // On the store a product costs what its card says; the admin list keeps the product's own price.
        query = storefront is not null && sortBy is ProductSortBy.PriceAsc or ProductSortBy.PriceDesc
            ? ProductOffers.ByPrice(_dbContext, query, descending: sortBy is ProductSortBy.PriceDesc).ThenByDescending(p => p.CreatedOnUtc)
            : ApplySort(query, sortBy);

        var totalCount = await query.CountAsync(cancellationToken);

        // pageSize == -1 is the "show all" sentinel from the catalog UI's page-size control — resolve
        // it here (rather than trusting a raw huge number from the client) to a real page size capped
        // at MaxAllPageSize, mirroring how BulkProductSelectionResolver.MaxMatches caps "select all
        // matching" elsewhere in this module. The capped value (not -1) flows into the PagedResult
        // below so the frontend renders the true count it actually received.
        const int MaxAllPageSize = 5000;
        const int MaxPublicPageSize = 100;
        var maxPageSize = IsStaff ? MaxAllPageSize : MaxPublicPageSize;
        var effectivePageSize = request.PageSize == -1
            ? Math.Max(1, Math.Min(totalCount, maxPageSize))
            : Math.Min(request.PageSize, maxPageSize);
        var effectivePageNumber = request.PageSize == -1 ? 1 : request.PageNumber;

        var rows = await query
            .Skip((effectivePageNumber - 1) * effectivePageSize)
            .Take(effectivePageSize)
            .Select(p => new
            {
                p.Id,
                p.NameAr,
                p.NameEn,
                p.DescriptionAr,
                p.DescriptionEn,
                p.Price,
                Status = p.Status.ToString(),
                p.CategoryId,
                CategoryName = _dbContext.Categories.FirstOrDefault(c => c.Id == p.CategoryId)!.NameEn,
                CategoryNameAr = _dbContext.Categories.FirstOrDefault(c => c.Id == p.CategoryId)!.NameAr,
                AdditionalCategoryIds = p.AdditionalCategories.Select(pc => pc.CategoryId).ToList(),
                ProductImageUrl = p.Images.FirstOrDefault(i => i.IsPrimary)!.Url
                    ?? p.Images.OrderBy(i => i.DisplayOrder).Select(i => i.Url).FirstOrDefault(),
                CategoryOwnImageUrl = _dbContext.Categories.FirstOrDefault(c => c.Id == p.CategoryId)!.ImageUrl,
                CategoryEffectiveImageUrl = _dbContext.Categories.FirstOrDefault(c => c.Id == p.CategoryId)!.EffectiveImageUrl,
                p.CreatedOnUtc,
                p.PublicReleaseOnUtc,
                CollectionIds = p.Collections.Select(pc => pc.CollectionId).ToList(),
                p.LastEditedByName,
                p.LastEditedOnUtc,
                p.PendingMergeIntoProductId,
                PendingMergeIntoProductName = p.PendingMergeIntoProductId == null
                    ? null
                    : _dbContext.Products.FirstOrDefault(t => t.Id == p.PendingMergeIntoProductId)!.NameEn,
                p.IsFavorite,
                p.BadgeTextEn,
                p.BadgeTextAr,
                p.BadgeColor,
                p.IsParentProduct,
            })
            .ToListAsync(cancellationToken);

        var rowIds = rows.Select(r => r.Id).ToList();
        var productAccessById = await _membershipAccess.GetProductsAccessAsync(_currentUser.UserId, rowIds, cancellationToken);
        var membershipAccess = await _membershipAccess.GetAccessInfoAsync(_currentUser.UserId, cancellationToken);

        var products = rows
            .Select(r =>
            {
                var displayImage = ProductDisplayImageResolver.Resolve(
                    r.ProductImageUrl, r.CategoryOwnImageUrl, r.CategoryEffectiveImageUrl);
                var access = productAccessById.GetValueOrDefault(r.Id, ProductAccessInfo.Unrestricted);
                var canPurchase = access.HasAccess
                    && GetProductByIdQueryHandler.IsReleasedFor(r.PublicReleaseOnUtc, membershipAccess);

                return new ProductDto(
                    r.Id,
                    r.NameAr,
                    r.NameEn,
                    r.DescriptionAr,
                    r.DescriptionEn,
                    r.Price,
                    r.Status,
                    r.CategoryId,
                    r.CategoryName,
                    r.CategoryNameAr,
                    r.AdditionalCategoryIds,
                    r.ProductImageUrl,
                    null,
                    r.CreatedOnUtc,
                    0,
                    IsStaff ? r.CollectionIds : [],
                    displayImage.Url,
                    displayImage.Source,
                    r.PublicReleaseOnUtc,
                    access.IsRestricted,
                    canPurchase,
                    access.RequiredPlanNames,
                    LastEditedByName: IsStaff ? r.LastEditedByName : null,
                    LastEditedOnUtc: IsStaff ? r.LastEditedOnUtc : null,
                    PendingMergeIntoProductId: r.PendingMergeIntoProductId,
                    PendingMergeIntoProductName: r.PendingMergeIntoProductName,
                    IsFavorite: IsStaff && r.IsFavorite,
                    BadgeTextEn: r.BadgeTextEn,
                    BadgeTextAr: r.BadgeTextAr,
                    BadgeColor: r.BadgeColor,
                    IsParentProduct: r.IsParentProduct);
            })
            .ToList();

        var productIds = products.Select(p => p.Id).ToList();
        // Instant codes kept on a variant that is currently On-Delivery stay saved for the admin but are never
        // counted as stock — the variant's stock there is its chat-delivery capacity only (added below).
        var stockByProduct = await _dbContext.ProductVariants
            .AsNoTracking()
            .Where(v => productIds.Contains(v.ProductId) && v.FulfillmentMode != FulfillmentMode.ChatDelivery)
            .Join(
                _dbContext.DigitalInventoryCodes.AsNoTracking().Where(c => c.Status == InventoryCodeStatus.Available),
                v => v.Id,
                c => c.VariantId,
                (v, c) => v.ProductId)
            .GroupBy(productId => productId)
            .Select(g => new { ProductId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.ProductId, x => x.Count, cancellationToken);

        // ChatDelivery variants have no digital codes at all — their "stock" is the admin-set
        // remaining ManualDeliveryCapacity instead, summed in separately here since this handler
        // computes AvailableStock via its own bulk join rather than InventoryEngine's per-variant
        // snapshot (which already folds capacity in for other callers — see its own doc comment).
        var chatDeliveryVariantRows = await _dbContext.ProductVariants
            .AsNoTracking()
            .Where(v => productIds.Contains(v.ProductId) && v.FulfillmentMode == FulfillmentMode.ChatDelivery && !v.IsDeleted)
            .Select(v => new { v.ProductId, v.ManualDeliveryCapacity })
            .ToListAsync(cancellationToken);

        var chatDeliveryCapacityByProduct = chatDeliveryVariantRows
            .GroupBy(v => v.ProductId)
            .ToDictionary(g => g.Key, g => g.Sum(v => v.ManualDeliveryCapacity ?? 0));

        var hasChatDeliveryVariantByProduct = chatDeliveryVariantRows
            .Select(v => v.ProductId)
            .ToHashSet();

        var variantCountByProduct = await _dbContext.ProductVariants
            .AsNoTracking()
            .Where(v => productIds.Contains(v.ProductId) && !v.IsDeleted)
            .GroupBy(v => v.ProductId)
            .Select(g => new { ProductId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.ProductId, x => x.Count, cancellationToken);

        products = products
            .Select(p => p with
            {
                AvailableStock = stockByProduct.GetValueOrDefault(p.Id, 0) + chatDeliveryCapacityByProduct.GetValueOrDefault(p.Id, 0),
                HasChatDeliveryVariant = hasChatDeliveryVariantByProduct.Contains(p.Id),
                VariantCount = variantCountByProduct.GetValueOrDefault(p.Id, 0),
            })
            .ToList();

        if (storefront is not null && await storefront.MatchingVariantsAsync(productIds, cancellationToken) is { } matching)
        {
            products = products.Select(p => p with { MatchingVariantIds = matching[p.Id].ToList() }).ToList();
        }

        // "Starting from" price for products fulfilled (fully or partly) by automated suppliers — the
        // cheapest eligible supplier's price (via EffectivePriceResolver's same fallback chain) across
        // the product's SupplierFirst/SupplierOnly variants. Products with no such variant, or none
        // currently priced by a supplier, keep the unchanged Product.Price column read above.
        var basePrices = products.ToDictionary(p => p.Id, p => p.Price);
        var routedVariantRows = await _dbContext.ProductVariants
            .AsNoTracking()
            .Where(v => productIds.Contains(v.ProductId)
                && (v.FulfillmentMode == FulfillmentMode.SupplierFirst || v.FulfillmentMode == FulfillmentMode.SupplierOnly))
            .Select(v => new { v.Id, v.ProductId })
            .ToListAsync(cancellationToken);

        if (routedVariantRows.Count > 0)
        {
            var supplierEffectivePrices = await _fulfillmentRouter.GetEffectivePriceOverridesBulkAsync(
                routedVariantRows.Select(v => v.Id), cancellationToken);

            var minEffectivePriceByProduct = routedVariantRows
                .Where(v => supplierEffectivePrices.ContainsKey(v.Id))
                .GroupBy(v => v.ProductId)
                .ToDictionary(g => g.Key, g => g.Min(v => supplierEffectivePrices[v.Id]));

            if (minEffectivePriceByProduct.Count > 0)
            {
                products = products
                    .Select(p => minEffectivePriceByProduct.TryGetValue(p.Id, out var minPrice) ? p with { Price = minPrice } : p)
                    .ToList();
            }
        }

        if (IsStaff && products.Count > 0)
        {
            // Sale = what each variant sells for before any supplier-derived price: its own override, else the
            // product's base price. Supplier-derived prices already show in the list Price column above.
            var baseVariantRows = await _dbContext.ProductVariants
                .AsNoTracking()
                .Where(v => productIds.Contains(v.ProductId) && !v.IsDeleted)
                .Select(v => new { v.ProductId, v.PriceOverride, v.CostPrice, v.MemberPrice, v.ComparePrice, v.SalePrice, v.SaleStartsOn, v.SaleEndsOn, v.Sku, v.SortOrder })
                .ToListAsync(cancellationToken);

            var variantsByProduct = baseVariantRows.ToLookup(v => v.ProductId);

            static (decimal? Min, decimal? Max) Range(IEnumerable<decimal> values)
            {
                var list = values.ToList();
                return list.Count == 0 ? (null, null) : (list.Min(), list.Max());
            }

            static decimal? Margin(decimal? price, decimal? cost) =>
                price > 0 && cost is not null ? decimal.Round((price.Value - cost.Value) / price.Value * 100, 1) : null;

            products = products
                .Select(p =>
                {
                    var basePrice = basePrices[p.Id];
                    var variants = variantsByProduct[p.Id].ToList();
                    // Cost is only for staff holding ViewCosts; everyone else gets sale/member tiers without it.
                    var (costMin, costMax) = CanViewCosts
                        ? Range(variants.Where(v => v.CostPrice.HasValue).Select(v => v.CostPrice!.Value))
                        : (null, null);
                    var (memberMin, memberMax) = Range(variants.Where(v => v.MemberPrice.HasValue).Select(v => v.MemberPrice!.Value));
                    var (saleMin, saleMax) = variants.Count == 0
                        ? (basePrice, basePrice)
                        : Range(variants.Select(v => v.PriceOverride ?? basePrice));
                    var onSale = variants.Where(v => v.SalePrice.HasValue).ToList();
                    var (promoMin, promoMax) = Range(onSale.Select(v => v.SalePrice!.Value));
                    var windows = onSale.Select(v => (v.SaleStartsOn, v.SaleEndsOn)).Distinct().ToList();
                    var (compareMin, compareMax) = Range(variants.Where(v => v.ComparePrice.HasValue).Select(v => v.ComparePrice!.Value));
                    (decimal? Min, decimal? Max) Margins(IEnumerable<decimal?> values) =>
                        CanViewCosts ? Range(values.Where(m => m.HasValue).Select(m => m!.Value)) : (null, null);
                    var (marginMin, marginMax) = Margins(variants.Select(v => Margin(v.PriceOverride ?? basePrice, v.CostPrice)));
                    var (promoMarginMin, promoMarginMax) = Margins(onSale.Select(v => Margin(v.SalePrice, v.CostPrice)));
                    var (memberMarginMin, memberMarginMax) = Margins(variants.Select(v => Margin(v.MemberPrice, v.CostPrice)));
                    var representativeSku = variants.OrderBy(v => v.SortOrder).Select(v => v.Sku).FirstOrDefault();

                    return p with
                    {
                        PriceTiers = new ProductPriceTiersDto(
                            costMin, costMax, saleMin, saleMax, memberMin, memberMax, basePrice, promoMin, promoMax,
                            windows.Count == 1 ? windows[0].SaleStartsOn : null, windows.Count == 1 ? windows[0].SaleEndsOn : null, windows.Count > 1,
                            compareMin, compareMax, marginMin, marginMax, promoMarginMin, promoMarginMax, memberMarginMin, memberMarginMax),
                        RepresentativeSku = representativeSku,
                    };
                })
                .ToList();
        }

        if (!string.IsNullOrWhiteSpace(request.SearchTerm))
        {
            await TryLogSearchAsync(SearchInput.Clean(request.SearchTerm)!, totalCount, cancellationToken);
        }

        return Result.Success(new PagedResult<ProductDto>(products, effectivePageNumber, effectivePageSize, totalCount));
    }

    private async Task TryLogSearchAsync(string searchTerm, int resultCount, CancellationToken cancellationToken)
    {
        try
        {
            _dbContext.SearchQueryLogs.Add(SearchQueryLog.Create(
                searchTerm,
                resultCount,
                _currentUser.UserId));
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Best-effort search query logging failed.");
        }
    }

    /// <summary>The caller is catalog staff: an OTP-verified admin who holds Catalog.Products.View (not merely any admin token).</summary>
    private bool IsStaff => _permissions.Has(CatalogPermissions.ProductsView);

    private bool CanViewCosts => _permissions.Has(CatalogPermissions.ViewCosts);

    private static bool IsCostSort(ProductSortBy? sortBy) => sortBy is
        ProductSortBy.CostAsc or ProductSortBy.CostDesc or ProductSortBy.MarginAsc or ProductSortBy.MarginDesc;

    private static bool IsStockSort(ProductSortBy? sortBy) => sortBy is ProductSortBy.StockAsc or ProductSortBy.StockDesc;

    private IQueryable<Domain.Products.Product> ApplySort(
        IQueryable<Domain.Products.Product> query,
        ProductSortBy? sortBy)
    {
        return sortBy switch
        {
            ProductSortBy.Oldest => query.OrderBy(p => p.CreatedOnUtc),
            ProductSortBy.Popular => query
                .OrderByDescending(p => _dbContext.ProductViewEvents.Count(e => e.ProductId == p.Id))
                .ThenByDescending(p => p.CreatedOnUtc),
            ProductSortBy.PriceAsc => query.OrderBy(p => p.Price).ThenByDescending(p => p.CreatedOnUtc),
            ProductSortBy.PriceDesc => query.OrderByDescending(p => p.Price).ThenByDescending(p => p.CreatedOnUtc),
            ProductSortBy.NameAsc => query.OrderBy(p => p.NameEn).ThenByDescending(p => p.CreatedOnUtc),
            ProductSortBy.NameDesc => query.OrderByDescending(p => p.NameEn).ThenByDescending(p => p.CreatedOnUtc),
            ProductSortBy.CategoryAsc => query
                .OrderBy(p => _dbContext.Categories.FirstOrDefault(c => c.Id == p.CategoryId)!.NameEn)
                .ThenByDescending(p => p.CreatedOnUtc),
            ProductSortBy.CategoryDesc => query
                .OrderByDescending(p => _dbContext.Categories.FirstOrDefault(c => c.Id == p.CategoryId)!.NameEn)
                .ThenByDescending(p => p.CreatedOnUtc),
            ProductSortBy.StatusAsc => query.OrderBy(p => p.Status).ThenByDescending(p => p.CreatedOnUtc),
            ProductSortBy.StatusDesc => query.OrderByDescending(p => p.Status).ThenByDescending(p => p.CreatedOnUtc),
            ProductSortBy.StockAsc => query
                .OrderBy(p => _dbContext.ProductVariants
                    .Where(v => v.ProductId == p.Id)
                    .Join(
                        _dbContext.DigitalInventoryCodes.Where(c => c.Status == InventoryCodeStatus.Available),
                        v => v.Id,
                        c => c.VariantId,
                        (v, c) => c.Id)
                    .Count())
                .ThenByDescending(p => p.CreatedOnUtc),
            ProductSortBy.StockDesc => query
                .OrderByDescending(p => _dbContext.ProductVariants
                    .Where(v => v.ProductId == p.Id)
                    .Join(
                        _dbContext.DigitalInventoryCodes.Where(c => c.Status == InventoryCodeStatus.Available),
                        v => v.Id,
                        c => c.VariantId,
                        (v, c) => c.Id)
                    .Count())
                .ThenByDescending(p => p.CreatedOnUtc),
            // Cost / margin come from the variants (the cheapest cost is what the table shows). Products with no
            // cost set sort last in both directions so the useful rows come first.
            ProductSortBy.CostAsc => query
                .OrderBy(p => _dbContext.ProductVariants.Any(v => v.ProductId == p.Id && v.CostPrice != null) ? 0 : 1)
                .ThenBy(p => _dbContext.ProductVariants
                    .Where(v => v.ProductId == p.Id && v.CostPrice != null)
                    .Min(v => v.CostPrice))
                .ThenByDescending(p => p.CreatedOnUtc),
            ProductSortBy.CostDesc => query
                .OrderBy(p => _dbContext.ProductVariants.Any(v => v.ProductId == p.Id && v.CostPrice != null) ? 0 : 1)
                .ThenByDescending(p => _dbContext.ProductVariants
                    .Where(v => v.ProductId == p.Id && v.CostPrice != null)
                    .Min(v => v.CostPrice))
                .ThenByDescending(p => p.CreatedOnUtc),
            ProductSortBy.MarginAsc => query
                .OrderBy(p => p.Price > 0 && _dbContext.ProductVariants.Any(v => v.ProductId == p.Id && v.CostPrice != null) ? 0 : 1)
                .ThenBy(p => (p.Price - _dbContext.ProductVariants
                    .Where(v => v.ProductId == p.Id && v.CostPrice != null)
                    .Min(v => v.CostPrice)) / (p.Price == 0 ? 1 : p.Price))
                .ThenByDescending(p => p.CreatedOnUtc),
            ProductSortBy.MarginDesc => query
                .OrderBy(p => p.Price > 0 && _dbContext.ProductVariants.Any(v => v.ProductId == p.Id && v.CostPrice != null) ? 0 : 1)
                .ThenByDescending(p => (p.Price - _dbContext.ProductVariants
                    .Where(v => v.ProductId == p.Id && v.CostPrice != null)
                    .Min(v => v.CostPrice)) / (p.Price == 0 ? 1 : p.Price))
                .ThenByDescending(p => p.CreatedOnUtc),
            ProductSortBy.Newest => query.OrderByDescending(p => p.CreatedOnUtc),
            _ => query.OrderByDescending(p => p.CreatedOnUtc),
        };
    }
}
