using HAMBOX.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Contracts;
using HAMBOX.Modules.Catalog.Application.Errors;
using HAMBOX.Modules.Catalog.Application.Services;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Application.Features.Inventory;

public sealed record GetInventoryStatisticsQuery(Guid? ProductId, Guid? VariantId) : IRequest<Result<InventoryStatisticsDto>>;

internal sealed class GetInventoryStatisticsQueryHandler : IRequestHandler<GetInventoryStatisticsQuery, Result<InventoryStatisticsDto>>
{
    private readonly IInventoryEngine _engine;
    private readonly ICurrentUserPermissions _permissions;

    public GetInventoryStatisticsQueryHandler(IInventoryEngine engine, ICurrentUserPermissions permissions)
    {
        _engine = engine;
        _permissions = permissions;
    }

    public async Task<Result<InventoryStatisticsDto>> Handle(GetInventoryStatisticsQuery request, CancellationToken cancellationToken)
    {
        var stats = await _engine.GetStatisticsAsync(request.ProductId, request.VariantId, cancellationToken);
        var canViewCosts = _permissions.Has(CatalogPermissions.ViewCosts);
        return Result.Success(new InventoryStatisticsDto(
            stats.Available, stats.Reserved, stats.Sold, stats.Expired,
            stats.LowStockVariants, stats.OutOfStockVariants,
            canViewCosts ? stats.InventoryValue : null, canViewCosts ? stats.PurchaseCost : null,
            canViewCosts ? stats.EstimatedRevenue : null, canViewCosts ? stats.EstimatedProfit : null));
    }
}

public sealed record GetProductVariantsQuery(Guid ProductId) : IRequest<Result<IReadOnlyList<ProductVariantDto>>>;

internal sealed class GetProductVariantsQueryHandler : IRequestHandler<GetProductVariantsQuery, Result<IReadOnlyList<ProductVariantDto>>>
{
    private readonly ICatalogDbContext _db;
    private readonly IInventoryEngine _engine;
    private readonly ICurrentUserPermissions _permissions;

    public GetProductVariantsQueryHandler(ICatalogDbContext db, IInventoryEngine engine, ICurrentUserPermissions permissions)
    {
        _db = db;
        _engine = engine;
        _permissions = permissions;
    }

    public async Task<Result<IReadOnlyList<ProductVariantDto>>> Handle(GetProductVariantsQuery request, CancellationToken cancellationToken)
    {
        var variants = await _db.ProductVariants
            .AsNoTracking()
            .Include(v => v.SelectedOptions)
            .Where(v => v.ProductId == request.ProductId && !v.IsDeleted)
            .OrderBy(v => v.SortOrder)
            .ToListAsync(cancellationToken);

        var variantIds = variants.Select(v => v.Id).ToList();
        var stock = await _engine.GetVariantStockBulkAsync(variantIds, cancellationToken);

        var codeCounts = variantIds.Count == 0
            ? new Dictionary<Guid, int>()
            : await _db.DigitalInventoryCodes
                .AsNoTracking()
                .Where(code => variantIds.Contains(code.VariantId))
                .GroupBy(code => code.VariantId)
                .Select(group => new { VariantId = group.Key, Count = group.Count() })
                .ToDictionaryAsync(entry => entry.VariantId, entry => entry.Count, cancellationToken);

        var canViewCosts = _permissions.Has(CatalogPermissions.ViewCosts);

        // Which variants are complete (one option from every group that applies) and which share the very same options.
        var groups = await _db.ProductOptionGroups
            .AsNoTracking()
            .Include(g => g.Options)
            .Where(g => g.ProductId == request.ProductId)
            .ToListAsync(cancellationToken);
        var validKeys = VariantCombinationHelper.BuildValidCombinationKeys(groups);
        var optionMeta = groups
            .SelectMany(g => g.Options.Select(o => new { o.Id, GroupSortOrder = g.SortOrder, o.Label, o.LabelAr, o.SortOrder }))
            .ToDictionary(o => o.Id);
        var firstSkuByKey = new Dictionary<string, string>();
        var duplicateOfSku = new Dictionary<Guid, string>();
        foreach (var variant in variants)
        {
            var optionIds = variant.SelectedOptions.Select(o => o.OptionId).ToList();
            if (optionIds.Count == 0)
            {
                continue;
            }

            var key = VariantCombinationHelper.NormalizeCombinationKey(optionIds);
            if (firstSkuByKey.TryGetValue(key, out var firstSku))
            {
                duplicateOfSku[variant.Id] = firstSku;
            }
            else
            {
                firstSkuByKey[key] = variant.Sku;
            }
        }

        var dtos = variants.Select(v =>
        {
            var optionIdList = v.SelectedOptions.Select(o => o.OptionId).ToList();
            var selected = optionIdList
                .Where(optionMeta.ContainsKey)
                .Select(id => optionMeta[id])
                .OrderBy(o => o.GroupSortOrder)
                .ThenBy(o => o.SortOrder)
                .ToList();
            var nameEnValues = selected.Select(o => o.Label).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var nameArValues = selected.Select(o => o.LabelAr).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var nameEn = v.NameEn ?? (nameEnValues.Count > 0 ? string.Join(" - ", nameEnValues) : v.Sku);
            var nameAr = v.NameAr ?? (nameArValues.Count == selected.Count && nameArValues.Count > 0 ? string.Join(" - ", nameArValues) : null);
            var isComplete = VariantCompleteness.IsComplete(optionIdList, groups, validKeys);
            var missing = isComplete ? null : VariantCombinationHelper.FindMissingGroups(optionIdList, groups).Select(g => g.DisplayName).ToList();
            stock.TryGetValue(v.Id, out var s);
            codeCounts.TryGetValue(v.Id, out var totalCodes);
            return new ProductVariantDto(
                v.Id, v.ProductId, v.PlanId, v.Sku, v.PriceOverride, v.ComparePrice,
                v.SortOrder, v.Status.ToString(), v.IsVisible, v.MembershipPlanId, v.LowStockThreshold,
                s?.Available ?? 0, s?.Reserved ?? 0, s?.Sold ?? 0, totalCodes,
                s?.IsLowStock ?? false, s?.IsOutOfStock ?? true,
                v.SelectedOptions.Select(o => o.OptionId).ToList(), v.FulfillmentMode.ToString(),
                canViewCosts ? v.CostPrice : null, v.MemberPrice, v.DescriptionHtml, v.ShowDescriptionInline,
                isComplete, missing, duplicateOfSku.GetValueOrDefault(v.Id), v.SalePrice, v.SaleStartsOn, v.SaleEndsOn,
                nameEn, nameAr);
        }).ToList();

        return Result.Success<IReadOnlyList<ProductVariantDto>>(dtos);
    }
}

public sealed record CreateProductVariantCommand(
    Guid ProductId,
    string Sku,
    Guid? PlanId,
    decimal? PriceOverride,
    decimal? ComparePrice,
    int SortOrder,
    Guid? MembershipPlanId,
    int LowStockThreshold,
    IReadOnlyList<Guid> OptionIds) : IRequest<Result<Guid>>;

internal sealed class CreateProductVariantCommandHandler : IRequestHandler<CreateProductVariantCommand, Result<Guid>>
{
    private readonly ICatalogDbContext _db;
    private readonly ICurrentUserService _currentUser;

    public CreateProductVariantCommandHandler(ICatalogDbContext db, ICurrentUserService currentUser)
    {
        _db = db;
        _currentUser = currentUser;
    }

    public async Task<Result<Guid>> Handle(CreateProductVariantCommand request, CancellationToken cancellationToken)
    {
        var productExists = await _db.Products.AnyAsync(p => p.Id == request.ProductId, cancellationToken);
        if (!productExists)
        {
            return Result.Failure<Guid>(CatalogErrors.ProductNotFound);
        }

        var optionGroups = await _db.ProductOptionGroups
            .AsNoTracking()
            .Include(g => g.Options)
            .Where(g => g.ProductId == request.ProductId)
            .ToListAsync(cancellationToken);

        var missingGroups = VariantCombinationHelper.FindMissingGroups(request.OptionIds, optionGroups);
        if (missingGroups.Count > 0)
        {
            return Result.Failure<Guid>(CatalogErrors.IncompleteVariantCombination(
                missingGroups.Select(g => g.DisplayName).ToList()));
        }

        var skuTaken = await _db.ProductVariants.IgnoreQueryFilters()
            .AnyAsync(v => v.Sku == request.Sku.Trim().ToUpper() && !v.IsDeleted, cancellationToken);
        if (skuTaken)
        {
            return Result.Failure<Guid>(CatalogErrors.VariantSkuExists);
        }

        var variant = ProductVariant.Create(
            request.ProductId,
            request.Sku,
            request.PlanId,
            request.PriceOverride,
            request.ComparePrice,
            request.SortOrder,
            request.LowStockThreshold);

        variant.SetOptions(request.OptionIds);

        if (request.OptionIds.Count == 0)
        {
            // A variant with no option combination is the "simple product, no option groups
            // needed" path (see the storefront-facing skip button) — the admin is adding this
            // one SKU specifically to sell it now, not staging one of several combinations, so
            // there's no draft review step to wait for. Variants tied to real option
            // combinations (Platform/Region/...) still default to Draft so multi-combination
            // setups can be reviewed before going live.
            variant.Activate();
        }

        var requestedOptionIds = request.OptionIds.Distinct().OrderBy(id => id).ToList();
        var existingVariants = await _db.ProductVariants
            .AsNoTracking()
            .Include(v => v.SelectedOptions)
            .Where(v => v.ProductId == request.ProductId && !v.IsDeleted)
            .ToListAsync(cancellationToken);

        var isDuplicate = existingVariants.Any(existing =>
        {
            var existingIds = existing.SelectedOptions.Select(o => o.OptionId).OrderBy(id => id).ToList();
            return existingIds.SequenceEqual(requestedOptionIds);
        });

        if (isDuplicate)
        {
            return Result.Failure<Guid>(CatalogErrors.DuplicateVariantCombination);
        }

        _db.ProductVariants.Add(variant);
        _db.InventoryAuditLogs.Add(InventoryAuditLog.Create(
            InventoryAuditAction.VariantCreated,
            productId: request.ProductId,
            variantId: variant.Id,
            performedByUserId: _currentUser.UserId));

        await _db.SaveChangesAsync(cancellationToken);
        return Result.Success(variant.Id);
    }
}

public sealed record ActivateProductVariantsCommand(Guid ProductId) : IRequest<Result<int>>;

internal sealed class ActivateProductVariantsCommandHandler : IRequestHandler<ActivateProductVariantsCommand, Result<int>>
{
    private readonly ICatalogDbContext _db;
    private readonly ICurrentUserService _currentUser;

    public ActivateProductVariantsCommandHandler(ICatalogDbContext db, ICurrentUserService currentUser)
    {
        _db = db;
        _currentUser = currentUser;
    }

    public async Task<Result<int>> Handle(ActivateProductVariantsCommand request, CancellationToken cancellationToken)
    {
        var variants = await _db.ProductVariants
            .Where(v => v.ProductId == request.ProductId && !v.IsDeleted)
            .ToListAsync(cancellationToken);

        if (variants.Count == 0)
        {
            return Result.Success(0);
        }

        // One without a price would sell for nothing, so it stays off.
        if (await _db.Products.FirstOrDefaultAsync(p => p.Id == request.ProductId, cancellationToken) is { } product)
        {
            variants.RemoveAll(v => !Products.CatalogLifecycle.HasPrice(v, product));
        }

        foreach (var variant in variants)
        {
            variant.Activate();
        }

        _db.InventoryAuditLogs.Add(InventoryAuditLog.Create(
            InventoryAuditAction.VariantUpdated,
            productId: request.ProductId,
            performedByUserId: _currentUser.UserId,
            details: $"Activated {variants.Count} variants"));

        await _db.SaveChangesAsync(cancellationToken);
        return Result.Success(variants.Count);
    }
}

public sealed record GetProductOptionGroupsQuery(Guid ProductId) : IRequest<Result<IReadOnlyList<ProductOptionGroupDto>>>;

internal sealed class GetProductOptionGroupsQueryHandler : IRequestHandler<GetProductOptionGroupsQuery, Result<IReadOnlyList<ProductOptionGroupDto>>>
{
    private readonly ICatalogDbContext _db;

    public GetProductOptionGroupsQueryHandler(ICatalogDbContext db) => _db = db;

    public async Task<Result<IReadOnlyList<ProductOptionGroupDto>>> Handle(GetProductOptionGroupsQuery request, CancellationToken cancellationToken)
    {
        var groups = await _db.ProductOptionGroups
            .AsNoTracking()
            .Include(g => g.Options)
            .Where(g => g.ProductId == request.ProductId)
            .OrderBy(g => g.SortOrder)
            .ToListAsync(cancellationToken);

        var dtos = groups.Select(g => new ProductOptionGroupDto(
            g.Id, g.ProductId, g.ParentOptionId, g.Key, g.DisplayName, g.SortOrder, g.IsRequired,
            g.Options.OrderBy(o => o.SortOrder).Select(o => new ProductOptionDto(o.Id, o.OptionGroupId, o.Value, o.Label, o.SortOrder, o.DescriptionHtml, o.ShowDescriptionInline, o.LabelAr)).ToList(),
            g.DescriptionHtml,
            g.ShowDescriptionInline,
            g.DisplayNameAr
        )).ToList();

        return Result.Success<IReadOnlyList<ProductOptionGroupDto>>(dtos);
    }
}

public sealed record CreateProductOptionGroupCommand(
    Guid ProductId,
    string Key,
    string DisplayName,
    int SortOrder,
    bool IsRequired,
    Guid? ParentOptionId = null) : IRequest<Result<Guid>>;

internal sealed class CreateProductOptionGroupCommandHandler : IRequestHandler<CreateProductOptionGroupCommand, Result<Guid>>
{
    private readonly ICatalogDbContext _db;
    private readonly ICurrentUserService _currentUser;

    public CreateProductOptionGroupCommandHandler(ICatalogDbContext db, ICurrentUserService currentUser)
    {
        _db = db;
        _currentUser = currentUser;
    }

    public async Task<Result<Guid>> Handle(CreateProductOptionGroupCommand request, CancellationToken cancellationToken)
    {
        if (request.ParentOptionId is { } parentOptionId)
        {
            var parentOptionBelongsToProduct = await _db.ProductOptions
                .Join(_db.ProductOptionGroups, o => o.OptionGroupId, g => g.Id, (o, g) => new { o.Id, g.ProductId })
                .AnyAsync(x => x.Id == parentOptionId && x.ProductId == request.ProductId, cancellationToken);

            if (!parentOptionBelongsToProduct)
            {
                return Result.Failure<Guid>(CatalogErrors.OptionNotFound);
            }
        }

        var keyTaken = await _db.ProductOptionGroups
            .AnyAsync(g => g.ProductId == request.ProductId && g.Key == request.Key.Trim().ToLower(), cancellationToken);
        if (keyTaken)
        {
            return Result.Failure<Guid>(CatalogErrors.OptionGroupKeyExists);
        }

        var group = ProductOptionGroup.Create(request.ProductId, request.Key, request.DisplayName, request.SortOrder, request.IsRequired, request.ParentOptionId);
        _db.ProductOptionGroups.Add(group);
        _db.InventoryAuditLogs.Add(InventoryAuditLog.Create(
            InventoryAuditAction.OptionGroupCreated,
            productId: request.ProductId,
            performedByUserId: _currentUser.UserId,
            details: request.Key));

        await _db.SaveChangesAsync(cancellationToken);
        return Result.Success(group.Id);
    }
}

public sealed record CreateProductOptionCommand(Guid OptionGroupId, string Value, string Label, int SortOrder, string? DescriptionHtml = null) : IRequest<Result<Guid>>;

internal sealed class CreateProductOptionCommandHandler : IRequestHandler<CreateProductOptionCommand, Result<Guid>>
{
    private readonly ICatalogDbContext _db;
    private readonly ICurrentUserService _currentUser;

    public CreateProductOptionCommandHandler(ICatalogDbContext db, ICurrentUserService currentUser)
    {
        _db = db;
        _currentUser = currentUser;
    }

    public async Task<Result<Guid>> Handle(CreateProductOptionCommand request, CancellationToken cancellationToken)
    {
        var group = await _db.ProductOptionGroups.FirstOrDefaultAsync(g => g.Id == request.OptionGroupId, cancellationToken);
        if (group is null)
        {
            return Result.Failure<Guid>(CatalogErrors.ProductNotFound);
        }

        var valueTaken = await _db.ProductOptions
            .AnyAsync(o => o.OptionGroupId == request.OptionGroupId && o.Value == request.Value.Trim().ToLower(), cancellationToken);
        if (valueTaken)
        {
            return Result.Failure<Guid>(CatalogErrors.OptionValueExists);
        }

        var descriptionHtml = ProductOptionDescriptionSanitizer.Sanitize(request.DescriptionHtml);
        var option = ProductOption.Create(request.OptionGroupId, request.Value, request.Label, request.SortOrder, descriptionHtml);
        _db.ProductOptions.Add(option);
        _db.InventoryAuditLogs.Add(InventoryAuditLog.Create(
            InventoryAuditAction.OptionCreated,
            productId: group.ProductId,
            performedByUserId: _currentUser.UserId,
            details: request.Value));

        await _db.SaveChangesAsync(cancellationToken);
        return Result.Success(option.Id);
    }
}
