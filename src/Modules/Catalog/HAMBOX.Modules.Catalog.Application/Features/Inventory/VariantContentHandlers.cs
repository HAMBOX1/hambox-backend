using HAMBOX.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Errors;
using HAMBOX.Modules.Catalog.Application.Services;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.SharedKernel.Errors;
using HAMBOX.SharedKernel.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Application.Features.Inventory;

public sealed record VariantLimitsDto(int? MaxPerOrder, int? MaxPerCustomerPerDay, bool RequiresManualReview, bool ExemptMembers);

/// <summary>What a variant says about itself. Null means it follows its product; an empty list means "none".</summary>
public sealed record VariantContentInput
{
    public string? NameEn { get; init; }
    public string? NameAr { get; init; }
    public string? DescriptionEn { get; init; }
    public string? DescriptionAr { get; init; }
    public string? AdditionalDescriptionAr { get; init; }
    public string? ImageUrl { get; init; }
    public Guid? CategoryId { get; init; }
    public IReadOnlyList<Guid>? CategoryIds { get; init; }
    public IReadOnlyList<Guid>? CollectionIds { get; init; }

    /// <summary>The filters the variant answers itself, by key. One that isn't listed follows the product.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? Filters { get; init; }

    public VariantLimitsDto? Limits { get; init; }
}

/// <param name="Inherited">What applies where the variant says nothing: its product's values, and the name built from its options.</param>
public sealed record VariantContentDto(Guid VariantId, Guid ProductId, string Sku, VariantContentInput Own, VariantContentInput Inherited);

public sealed record GetVariantContentQuery(Guid VariantId) : IRequest<Result<VariantContentDto>>;

/// <summary>Replaces everything the variant says about itself.</summary>
public sealed record SetVariantContentCommand(Guid VariantId, VariantContentInput Content) : IRequest<Result>;

internal sealed class VariantContentHandlers(ICatalogDbContext db, ICurrentUserService currentUser) :
    IRequestHandler<GetVariantContentQuery, Result<VariantContentDto>>,
    IRequestHandler<SetVariantContentCommand, Result>
{
    private const int NameLength = 200;
    private const int TextLength = 20_000;

    public async Task<Result<VariantContentDto>> Handle(GetVariantContentQuery request, CancellationToken cancellationToken)
    {
        var variant = await Variants().AsNoTracking().Include(v => v.SelectedOptions).FirstOrDefaultAsync(v => v.Id == request.VariantId && !v.IsDeleted, cancellationToken);
        if (variant is null)
        {
            return Result.Failure<VariantContentDto>(CatalogErrors.VariantNotFound);
        }

        var product = await db.Products.AsNoTracking().Include(p => p.AdditionalCategories).Include(p => p.Collections).Include(p => p.Images)
            .FirstAsync(p => p.Id == variant.ProductId, cancellationToken);
        var groups = await db.ProductOptionGroups.AsNoTracking().Include(g => g.Options).Where(g => g.ProductId == product.Id).ToListAsync(cancellationToken);
        var filters = await db.FilterDefinitions.AsNoTracking().Include(f => f.Values).ToDictionaryAsync(f => f.Id, cancellationToken);
        var values = filters.Values.SelectMany(f => f.Values).ToDictionary(v => v.Id, v => v.Value);
        var tags = await db.ProductFilterValues.AsNoTracking().Where(f => f.ProductId == product.Id).ToListAsync(cancellationToken);

        var own = new VariantContentInput
        {
            NameEn = variant.NameEn,
            NameAr = variant.NameAr,
            DescriptionEn = variant.DescriptionEn,
            DescriptionAr = variant.DescriptionAr,
            AdditionalDescriptionAr = variant.AdditionalDescriptionAr,
            ImageUrl = variant.ImageUrl,
            CategoryId = variant.CategoryId,
            CategoryIds = variant.HasOwnCategories ? variant.Categories.Select(c => c.CategoryId).ToList() : null,
            CollectionIds = variant.HasOwnCollections ? variant.Collections.Select(c => c.CollectionId).ToList() : null,
            Filters = variant.Filters.Where(f => filters.ContainsKey(f.FilterId)).ToDictionary(
                f => filters[f.FilterId].Key,
                f => (IReadOnlyList<string>)variant.FilterValues.Where(v => v.FilterId == f.FilterId && values.ContainsKey(v.FilterValueId)).Select(v => values[v.FilterValueId]).ToList()),
            Limits = variant.HasOwnLimits ? Limits(VariantContent.Limits(variant, product)) : null,
        };
        var options = VariantContent.OrderedOptions(variant, groups);
        var inherited = new VariantContentInput
        {
            NameEn = VariantContent.Compose(product.NameEn, options.Select(o => o.Label)),
            NameAr = VariantContent.Compose(
                string.IsNullOrWhiteSpace(product.NameAr) ? product.NameEn : product.NameAr, options.Select(o => string.IsNullOrWhiteSpace(o.LabelAr) ? o.Label : o.LabelAr!)),
            DescriptionEn = product.DescriptionEn,
            DescriptionAr = product.DescriptionAr,
            ImageUrl = product.Images.OrderByDescending(i => i.IsPrimary).ThenBy(i => i.DisplayOrder).FirstOrDefault()?.Url,
            CategoryId = product.CategoryId,
            CategoryIds = product.AdditionalCategories.Select(c => c.CategoryId).ToList(),
            CollectionIds = product.Collections.Select(c => c.CollectionId).ToList(),
            Filters = tags.Where(t => filters.ContainsKey(t.FilterId) && values.ContainsKey(t.FilterValueId)).GroupBy(t => t.FilterId)
                .ToDictionary(g => filters[g.Key].Key, g => (IReadOnlyList<string>)g.Select(t => values[t.FilterValueId]).ToList()),
            Limits = Limits(VariantContent.Limits(null, product)),
        };
        return Result.Success(new VariantContentDto(variant.Id, product.Id, variant.Sku, own, inherited));
    }

    public async Task<Result> Handle(SetVariantContentCommand request, CancellationToken cancellationToken)
    {
        var variant = await Variants().FirstOrDefaultAsync(v => v.Id == request.VariantId && !v.IsDeleted, cancellationToken);
        if (variant is null)
        {
            return Result.Failure(CatalogErrors.VariantNotFound);
        }

        var content = request.Content;
        if (Problem(content) is { } problem)
        {
            return Refuse(problem);
        }

        var categories = (content.CategoryIds ?? []).Concat(content.CategoryId is { } main ? [main] : []).Distinct().ToList();
        if (await db.Categories.CountAsync(c => categories.Contains(c.Id), cancellationToken) != categories.Count)
        {
            return Refuse("One of the chosen categories no longer exists.");
        }

        var collections = (content.CollectionIds ?? []).Distinct().ToList();
        if (await db.ProductCollections.CountAsync(c => collections.Contains(c.Id), cancellationToken) != collections.Count)
        {
            return Refuse("One of the chosen internal categories no longer exists.");
        }

        var chosen = new Dictionary<Guid, List<Guid>>();
        if (content.Filters is { Count: > 0 } answers)
        {
            var definitions = await db.FilterDefinitions.AsNoTracking().Include(f => f.Values).ToDictionaryAsync(f => f.Key, cancellationToken);
            foreach (var (key, values) in answers)
            {
                if (!definitions.TryGetValue(FilterDefinition.NormalizeKey(key), out var definition))
                {
                    return Refuse($"The filter '{key}' no longer exists.");
                }

                var wanted = values.Select(FilterDefinition.NormalizeKey).Distinct().ToList();
                if (wanted.Find(v => definition.Values.All(x => x.Value != v)) is { } unknown)
                {
                    return Refuse($"'{unknown}' is not a value of the filter {definition.NameEn}.");
                }

                if (!definition.IsMultiSelect && wanted.Count > 1)
                {
                    return Refuse($"The filter {definition.NameEn} takes one value only.");
                }

                chosen[definition.Id] = definition.Values.Where(v => wanted.Contains(v.Value)).Select(v => v.Id).ToList();
            }
        }

        variant.SetNames(content.NameEn, content.NameAr);
        variant.SetDescriptions(content.DescriptionEn, content.DescriptionAr);
        variant.SetAdditionalDescriptionAr(ProductOptionDescriptionSanitizer.Sanitize(content.AdditionalDescriptionAr));
        variant.SetImage(content.ImageUrl);
        variant.SetCategory(content.CategoryId);
        variant.SetCategories(content.CategoryIds);
        variant.SetCollections(content.CollectionIds);
        foreach (var filter in variant.Filters.Select(f => f.FilterId).Union(chosen.Keys).ToList())
        {
            variant.SetFilter(filter, chosen.GetValueOrDefault(filter));
        }

        if (content.Limits is { } limits)
        {
            variant.SetLimits(limits.MaxPerOrder, limits.MaxPerCustomerPerDay, limits.RequiresManualReview, limits.ExemptMembers);
        }
        else
        {
            variant.InheritLimits();
        }

        db.InventoryAuditLogs.Add(InventoryAuditLog.Create(
            InventoryAuditAction.VariantUpdated, productId: variant.ProductId, variantId: variant.Id, performedByUserId: currentUser.UserId, details: "Own content"));
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }

    private IQueryable<ProductVariant> Variants() =>
        db.ProductVariants.Include(v => v.Categories).Include(v => v.Collections).Include(v => v.Filters).Include(v => v.FilterValues);

    private static VariantLimitsDto Limits(EffectiveLimits limits) => new(limits.PerOrder, limits.PerUserPerDay, limits.RequiresManualReview, limits.ExemptMembers);

    private static Result Refuse(string message) => Result.Failure(new Error("Inventory.InvalidVariantContent", message));

    private static string? Problem(VariantContentInput content)
    {
        if (content.NameEn?.Trim().Length > NameLength || content.NameAr?.Trim().Length > NameLength)
        {
            return $"A name can't be longer than {NameLength} letters.";
        }

        if (new[] { content.DescriptionEn, content.DescriptionAr, content.AdditionalDescriptionAr }.Any(t => t?.Length > TextLength))
        {
            return $"A description can't be longer than {TextLength:N0} letters.";
        }

        if (content.Limits is { } limits && (limits.MaxPerOrder is < 1 || limits.MaxPerCustomerPerDay is < 1))
        {
            return "A purchase limit is at least 1.";
        }

        return IsPicture(content.ImageUrl) ? null : "The picture's address is not valid.";
    }

    /// <summary>A file of the store itself or a web address; anything else could run in a customer's browser.</summary>
    internal static bool IsPicture(string? url) => string.IsNullOrWhiteSpace(url)
        || (url.Length <= 2048
            && ((url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal))
                || (Uri.TryCreate(url, UriKind.Absolute, out var address) && address.Scheme is "https" or "http")));
}
