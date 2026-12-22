using HAMBOX.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Errors;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Application.Features.Products;

public sealed record PublishProductCommand(Guid ProductId) : IRequest<Result>;
public sealed record DeactivateProductCommand(Guid ProductId) : IRequest<Result>;
public sealed record ArchiveProductCommand(Guid ProductId) : IRequest<Result>;
public sealed record RestoreProductCommand(Guid ProductId) : IRequest<Result>;
public sealed record DuplicateProductCommand(Guid ProductId, string? NameSuffix) : IRequest<Result<Guid>>;
public sealed record SetPendingMergeCommand(Guid ProductId, Guid TargetProductId) : IRequest<Result>;
public sealed record ClearPendingMergeCommand(Guid ProductId) : IRequest<Result>;
public sealed record SetProductFavoriteCommand(Guid ProductId, bool IsFavorite) : IRequest<Result>;

/// <summary>Sets the product's public "How to use" text shown on its storefront page (null or empty clears it).</summary>
public sealed record SetProductUsageInstructionsCommand(Guid ProductId, string? Html) : IRequest<Result>;

/// <summary>Marks a product as a parent (a doorway to its variants) or back as a normal product.</summary>
public sealed record SetProductParentCommand(Guid ProductId, bool IsParentProduct) : IRequest<Result>;

internal sealed class SetProductParentCommandHandler(ICatalogDbContext db) : IRequestHandler<SetProductParentCommand, Result>
{
    public async Task<Result> Handle(SetProductParentCommand request, CancellationToken cancellationToken)
    {
        var product = await db.Products.FirstOrDefaultAsync(p => p.Id == request.ProductId, cancellationToken);
        if (product is null)
        {
            return Result.Failure(CatalogErrors.ProductNotFound);
        }

        product.SetParentProduct(request.IsParentProduct);
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

public sealed record ProductPurchaseControlsDto(int? MaxQuantityPerOrder, int? MaxQuantityPerUserPerDay, bool RequiresManualReview, bool ExemptMembers = false);

public sealed record SetProductPurchaseControlsCommand(Guid ProductId, ProductPurchaseControlsDto Controls) : IRequest<Result>;

public sealed record GetProductPurchaseControlsQuery(Guid ProductId) : IRequest<Result<ProductPurchaseControlsDto>>;

internal sealed class PublishProductCommandHandler : IRequestHandler<PublishProductCommand, Result>
{
    private readonly ICatalogDbContext _db;

    public PublishProductCommandHandler(ICatalogDbContext db) => _db = db;

    public async Task<Result> Handle(PublishProductCommand request, CancellationToken cancellationToken)
    {
        var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == request.ProductId, cancellationToken);
        if (product is null)
        {
            return Result.Failure(CatalogErrors.ProductNotFound);
        }

        // Check sellability BEFORE mutating: bulk publish loops this handler on one shared DbContext, so a product
        // flipped to Active in memory and then rejected would be persisted by the next product's SaveChanges.
        if (product.Status is ProductStatus.Draft or ProductStatus.Inactive)
        {
            var publishable = await ProductPublishGuard.CheckAsync(_db, product, cancellationToken);
            if (publishable.IsFailure)
            {
                return publishable;
            }
        }

        try
        {
            product.Activate();
        }
        catch (InvalidOperationException ex)
        {
            return Result.Failure(new HAMBOX.SharedKernel.Errors.Error(CatalogErrors.InvalidProductStatusTransition.Code, ex.Message));
        }

        // Same as the editor's follow-up "activate variants" step, so a bulk publish never leaves a live product
        // whose variants are still hidden drafts.
        var draftVariants = await _db.ProductVariants
            .Where(v => v.ProductId == product.Id && !v.IsDeleted && v.Status == ProductVariantStatus.Draft)
            .ToListAsync(cancellationToken);
        CatalogLifecycle.ActivateDrafts(product, draftVariants);

        await _db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

internal sealed class DeactivateProductCommandHandler : IRequestHandler<DeactivateProductCommand, Result>
{
    private readonly ICatalogDbContext _db;

    public DeactivateProductCommandHandler(ICatalogDbContext db) => _db = db;

    public async Task<Result> Handle(DeactivateProductCommand request, CancellationToken cancellationToken)
    {
        var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == request.ProductId, cancellationToken);
        if (product is null)
        {
            return Result.Failure(CatalogErrors.ProductNotFound);
        }

        try
        {
            product.Deactivate();
        }
        catch (InvalidOperationException ex)
        {
            return Result.Failure(new HAMBOX.SharedKernel.Errors.Error(CatalogErrors.InvalidProductStatusTransition.Code, ex.Message));
        }

        await _db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

internal sealed class ArchiveProductCommandHandler : IRequestHandler<ArchiveProductCommand, Result>
{
    private readonly ICatalogDbContext _db;

    public ArchiveProductCommandHandler(ICatalogDbContext db) => _db = db;

    public async Task<Result> Handle(ArchiveProductCommand request, CancellationToken cancellationToken)
    {
        var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == request.ProductId, cancellationToken);
        if (product is null)
        {
            return Result.Failure(CatalogErrors.ProductNotFound);
        }

        try
        {
            product.Archive();
        }
        catch (InvalidOperationException ex)
        {
            return Result.Failure(new HAMBOX.SharedKernel.Errors.Error(CatalogErrors.InvalidProductStatusTransition.Code, ex.Message));
        }

        await _db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

internal sealed class RestoreProductCommandHandler : IRequestHandler<RestoreProductCommand, Result>
{
    private readonly ICatalogDbContext _db;

    public RestoreProductCommandHandler(ICatalogDbContext db) => _db = db;

    public async Task<Result> Handle(RestoreProductCommand request, CancellationToken cancellationToken)
    {
        var product = await _db.Products
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(p => p.Id == request.ProductId, cancellationToken);

        if (product is null)
        {
            return Result.Failure(CatalogErrors.ProductNotFound);
        }

        try
        {
            // "Restore" brings back either a soft-deleted product or an archived one (as a Draft).
            if (product.IsDeleted)
            {
                product.Restore();
            }
            else
            {
                product.Unarchive();
            }
        }
        catch (InvalidOperationException ex)
        {
            return Result.Failure(new HAMBOX.SharedKernel.Errors.Error(CatalogErrors.InvalidProductStatusTransition.Code, ex.Message));
        }

        await _db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

internal sealed class DuplicateProductCommandHandler : IRequestHandler<DuplicateProductCommand, Result<Guid>>
{
    /// <summary>Matches the Product.NameEn/NameAr column length.</summary>
    private const int ProductNameMaxLength = 200;

    private readonly ICatalogDbContext _db;
    private readonly ICurrentUserService _currentUser;

    public DuplicateProductCommandHandler(ICatalogDbContext db, ICurrentUserService currentUser)
    {
        _db = db;
        _currentUser = currentUser;
    }

    public async Task<Result<Guid>> Handle(DuplicateProductCommand request, CancellationToken cancellationToken)
    {
        var source = await _db.Products
            .AsNoTracking()
            .Include(p => p.Images)
            .Include(p => p.AdditionalCategories)
            .FirstOrDefaultAsync(p => p.Id == request.ProductId, cancellationToken);

        if (source is null)
        {
            return Result.Failure<Guid>(CatalogErrors.ProductNotFound);
        }

        var suffix = string.IsNullOrWhiteSpace(request.NameSuffix) ? " (Copy)" : request.NameSuffix.Trim();
        if (source.NameEn.Length + suffix.Length > ProductNameMaxLength || source.NameAr.Length + suffix.Length > ProductNameMaxLength)
        {
            return Result.Failure<Guid>(CatalogErrors.ProductNameTooLong);
        }

        var duplicate = Product.Create(
            source.NameAr + suffix,
            source.NameEn + suffix,
            source.DescriptionAr,
            source.DescriptionEn,
            source.Price,
            source.CategoryId);

        var duplicateAdditionalCategories = duplicate.SetAdditionalCategories(source.AdditionalCategories.Select(pc => pc.CategoryId));

        foreach (var image in source.Images.OrderBy(i => i.DisplayOrder))
        {
            duplicate.AddImage(
                image.Url,
                image.StorageKey,
                image.FileName,
                image.ContentType,
                image.FileSizeBytes,
                image.DisplayOrder,
                image.IsPrimary);
        }

        _db.Products.Add(duplicate);
        foreach (var newAdditionalCategory in duplicateAdditionalCategories)
        {
            _db.ProductCategories.Add(newAdditionalCategory);
        }

        var optionGroups = await _db.ProductOptionGroups
            .AsNoTracking()
            .Include(g => g.Options)
            .Where(g => g.ProductId == request.ProductId)
            .OrderBy(g => g.SortOrder)
            .ToListAsync(cancellationToken);

        var optionIdMap = new Dictionary<Guid, Guid>();

        foreach (var group in optionGroups)
        {
            var newGroup = ProductOptionGroup.Create(duplicate.Id, group.Key, group.DisplayName, group.SortOrder, group.IsRequired);
            _db.ProductOptionGroups.Add(newGroup);

            foreach (var option in group.Options.OrderBy(o => o.SortOrder))
            {
                var newOption = ProductOption.Create(newGroup.Id, option.Value, option.Label, option.SortOrder);
                _db.ProductOptions.Add(newOption);
                optionIdMap[option.Id] = newOption.Id;
            }
        }

        var variants = await _db.ProductVariants
            .AsNoTracking()
            .Include(v => v.SelectedOptions)
            .Include(v => v.Categories)
            .Include(v => v.Collections)
            .Include(v => v.Filters)
            .Include(v => v.FilterValues)
            .Where(v => v.ProductId == request.ProductId && !v.IsDeleted)
            .OrderBy(v => v.SortOrder)
            .ToListAsync(cancellationToken);

        foreach (var variant in variants)
        {
            var duplicateSku = BuildDuplicateSku(variant.Sku, "-COPY");
            var newVariant = ProductVariant.Create(
                duplicate.Id,
                duplicateSku,
                variant.PlanId,
                variant.PriceOverride,
                variant.ComparePrice,
                variant.SortOrder,
                variant.LowStockThreshold);

            newVariant.Update(
                duplicateSku,
                variant.PlanId,
                variant.PriceOverride,
                variant.ComparePrice,
                variant.SortOrder,
                ProductVariantStatus.Draft,
                false,
                variant.MembershipPlanId,
                variant.LowStockThreshold);

            var mappedOptionIds = variant.SelectedOptions
                .Select(o => optionIdMap.TryGetValue(o.OptionId, out var mapped) ? mapped : o.OptionId)
                .Where(id => optionIdMap.ContainsValue(id) || variant.SelectedOptions.Count == 0)
                .ToList();

            if (mappedOptionIds.Count > 0)
            {
                newVariant.SetOptions(mappedOptionIds);
            }

            newVariant.CopyContentFrom(variant);
            newVariant.SetDescription(variant.DescriptionHtml, variant.ShowDescriptionInline);
            _db.ProductVariants.Add(newVariant);
        }

        _db.InventoryAuditLogs.Add(InventoryAuditLog.Create(
            InventoryAuditAction.VariantCreated,
            productId: duplicate.Id,
            performedByUserId: _currentUser.UserId,
            details: $"Duplicated from product {request.ProductId}"));

        await _db.SaveChangesAsync(cancellationToken);
        return Result.Success(duplicate.Id);
    }

    private static string BuildDuplicateSku(string sourceSku, string suffix)
    {
        var token = Guid.NewGuid().ToString("N")[..8];
        var candidate = $"{sourceSku}{suffix}-{token}";
        return candidate.Length <= 100 ? candidate : candidate[..100];
    }
}

internal sealed class SetPendingMergeCommandHandler : IRequestHandler<SetPendingMergeCommand, Result>
{
    private readonly ICatalogDbContext _db;
    private readonly ICurrentUserService _currentUser;

    public SetPendingMergeCommandHandler(ICatalogDbContext db, ICurrentUserService currentUser)
    {
        _db = db;
        _currentUser = currentUser;
    }

    public async Task<Result> Handle(SetPendingMergeCommand request, CancellationToken cancellationToken)
    {
        if (request.ProductId == request.TargetProductId)
        {
            return Result.Failure(CatalogErrors.ProductPendingMergeSelfReference);
        }

        var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == request.ProductId, cancellationToken);
        if (product is null)
        {
            return Result.Failure(CatalogErrors.ProductNotFound);
        }

        var target = await _db.Products.FirstOrDefaultAsync(p => p.Id == request.TargetProductId, cancellationToken);
        if (target is null)
        {
            return Result.Failure(CatalogErrors.ProductNotFound);
        }

        if (target.PendingMergeIntoProductId is not null)
        {
            return Result.Failure(CatalogErrors.ProductPendingMergeTargetAlsoPending);
        }

        product.SetPendingMerge(request.TargetProductId);

        _db.InventoryAuditLogs.Add(InventoryAuditLog.Create(
            InventoryAuditAction.PendingMergeSet,
            productId: product.Id,
            performedByUserId: _currentUser.UserId,
            details: $"Marked as pending merge into product '{target.NameEn}' ({target.Id})"));

        await _db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

internal sealed class ClearPendingMergeCommandHandler : IRequestHandler<ClearPendingMergeCommand, Result>
{
    private readonly ICatalogDbContext _db;
    private readonly ICurrentUserService _currentUser;

    public ClearPendingMergeCommandHandler(ICatalogDbContext db, ICurrentUserService currentUser)
    {
        _db = db;
        _currentUser = currentUser;
    }

    public async Task<Result> Handle(ClearPendingMergeCommand request, CancellationToken cancellationToken)
    {
        var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == request.ProductId, cancellationToken);
        if (product is null)
        {
            return Result.Failure(CatalogErrors.ProductNotFound);
        }

        if (product.PendingMergeIntoProductId is null)
        {
            return Result.Failure(CatalogErrors.ProductNotPendingMerge);
        }

        product.ClearPendingMerge();

        _db.InventoryAuditLogs.Add(InventoryAuditLog.Create(
            InventoryAuditAction.PendingMergeCleared,
            productId: product.Id,
            performedByUserId: _currentUser.UserId));

        await _db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

internal sealed class SetProductFavoriteCommandHandler : IRequestHandler<SetProductFavoriteCommand, Result>
{
    private readonly ICatalogDbContext _db;

    public SetProductFavoriteCommandHandler(ICatalogDbContext db) => _db = db;

    public async Task<Result> Handle(SetProductFavoriteCommand request, CancellationToken cancellationToken)
    {
        var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == request.ProductId, cancellationToken);
        if (product is null)
        {
            return Result.Failure(CatalogErrors.ProductNotFound);
        }

        product.SetFavorite(request.IsFavorite);

        await _db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

internal sealed class SetProductPurchaseControlsCommandHandler : IRequestHandler<SetProductPurchaseControlsCommand, Result>
{
    private readonly ICatalogDbContext _db;

    public SetProductPurchaseControlsCommandHandler(ICatalogDbContext db) => _db = db;

    public async Task<Result> Handle(SetProductPurchaseControlsCommand request, CancellationToken cancellationToken)
    {
        var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == request.ProductId, cancellationToken);
        if (product is null)
        {
            return Result.Failure(CatalogErrors.ProductNotFound);
        }

        var controls = request.Controls;
        if (controls.MaxQuantityPerOrder is <= 0 || controls.MaxQuantityPerUserPerDay is <= 0)
        {
            return Result.Failure(CatalogErrors.InvalidPurchaseLimit);
        }

        product.SetPurchaseControls(controls.MaxQuantityPerOrder, controls.MaxQuantityPerUserPerDay, controls.RequiresManualReview, controls.ExemptMembers);

        await _db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

internal sealed class GetProductPurchaseControlsQueryHandler : IRequestHandler<GetProductPurchaseControlsQuery, Result<ProductPurchaseControlsDto>>
{
    private readonly ICatalogDbContext _db;

    public GetProductPurchaseControlsQueryHandler(ICatalogDbContext db) => _db = db;

    public async Task<Result<ProductPurchaseControlsDto>> Handle(GetProductPurchaseControlsQuery request, CancellationToken cancellationToken)
    {
        var product = await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == request.ProductId, cancellationToken);
        return product is null
            ? Result.Failure<ProductPurchaseControlsDto>(CatalogErrors.ProductNotFound)
            : Result.Success(new ProductPurchaseControlsDto(
                product.MaxQuantityPerOrder, product.MaxQuantityPerUserPerDay, product.RequiresManualReview, product.ExemptMembersFromPurchaseLimits));
    }
}

internal sealed class SetProductUsageInstructionsCommandHandler : IRequestHandler<SetProductUsageInstructionsCommand, Result>
{
    /// <summary>Plenty for a how-to guide, and a hard stop on a pasted book.</summary>
    public const int MaxLength = 20_000;

    private readonly ICatalogDbContext _db;

    public SetProductUsageInstructionsCommandHandler(ICatalogDbContext db) => _db = db;

    public async Task<Result> Handle(SetProductUsageInstructionsCommand request, CancellationToken cancellationToken)
    {
        if (request.Html is { Length: > MaxLength })
        {
            return Result.Failure(CatalogErrors.UsageInstructionsTooLong);
        }

        var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == request.ProductId, cancellationToken);
        if (product is null)
        {
            return Result.Failure(CatalogErrors.ProductNotFound);
        }

        // Rich text from the admin editor is shown to every visitor, so it goes through the same allow-list sanitizer as
        // option and category instructions: no scripts, no event handlers, no unsafe links.
        product.SetUsageInstructions(Services.ProductOptionDescriptionSanitizer.Sanitize(request.Html));
        await _db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}
