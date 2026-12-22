namespace HAMBOX.Modules.Catalog.Domain.Inventory;

/// <summary>
/// What a variant says about itself instead of taking it from its product. Null (or a false "has own" flag) means it follows the
/// product, so a later change to the product reaches it.
/// </summary>
public sealed partial class ProductVariant
{
    private readonly List<VariantCategory> _categories = [];
    private readonly List<VariantCollectionItem> _collections = [];
    private readonly List<VariantFilter> _filters = [];
    private readonly List<VariantFilterValue> _filterValues = [];

    /// <summary>Null: the name is built from the product's name and the chosen options.</summary>
    public string? NameEn { get; private set; }

    public string? NameAr { get; private set; }

    public string? DescriptionEn { get; private set; }

    public string? DescriptionAr { get; private set; }

    /// <summary>The Arabic of <see cref="DescriptionHtml"/>.</summary>
    public string? AdditionalDescriptionAr { get; private set; }

    public string? ImageUrl { get; private set; }

    public Guid? CategoryId { get; private set; }

    public bool HasOwnCategories { get; private set; }

    public bool HasOwnCollections { get; private set; }

    /// <summary>The four limits below go together: either all of them are the variant's own or all are the product's.</summary>
    public bool HasOwnLimits { get; private set; }

    public int? MaxQuantityPerOrder { get; private set; }

    public int? MaxQuantityPerUserPerDay { get; private set; }

    public bool RequiresManualReview { get; private set; }

    public bool ExemptMembersFromPurchaseLimits { get; private set; }

    public IReadOnlyCollection<VariantCategory> Categories => _categories.AsReadOnly();

    public IReadOnlyCollection<VariantCollectionItem> Collections => _collections.AsReadOnly();

    /// <summary>The filters this variant answers itself, also when the answer is "none".</summary>
    public IReadOnlyCollection<VariantFilter> Filters => _filters.AsReadOnly();

    public IReadOnlyCollection<VariantFilterValue> FilterValues => _filterValues.AsReadOnly();

    public void SetNames(string? en, string? ar)
    {
        NameEn = Own(en);
        NameAr = Own(ar);
    }

    public void SetDescriptions(string? en, string? ar)
    {
        DescriptionEn = Own(en);
        DescriptionAr = Own(ar);
    }

    public void SetAdditionalDescriptionAr(string? ar) => AdditionalDescriptionAr = Own(ar);

    public void SetImage(string? url) => ImageUrl = Own(url);

    public void SetCategory(Guid? categoryId) => CategoryId = categoryId;

    /// <summary>Null: follow the product. An empty list: none, whatever the product has.</summary>
    public void SetCategories(IEnumerable<Guid>? categoryIds)
    {
        HasOwnCategories = categoryIds is not null;
        Sync(_categories, categoryIds, c => c.CategoryId, id => new VariantCategory(Id, id));
    }

    public void SetCollections(IEnumerable<Guid>? collectionIds)
    {
        HasOwnCollections = collectionIds is not null;
        Sync(_collections, collectionIds, c => c.CollectionId, id => new VariantCollectionItem(Id, id));
    }

    public void SetFilter(Guid filterId, IEnumerable<Guid>? valueIds)
    {
        if (valueIds is null)
        {
            _filters.RemoveAll(f => f.FilterId == filterId);
        }
        else if (_filters.All(f => f.FilterId != filterId))
        {
            _filters.Add(new VariantFilter(Id, filterId));
        }

        var wanted = valueIds?.Distinct().ToList() ?? [];
        _filterValues.RemoveAll(v => v.FilterId == filterId && !wanted.Contains(v.FilterValueId));
        _filterValues.AddRange(wanted.Where(id => _filterValues.All(v => v.FilterValueId != id)).Select(id => new VariantFilterValue(Id, filterId, id)).ToList());
    }

    public void SetLimits(int? maxPerOrder, int? maxPerUserPerDay, bool requiresManualReview, bool exemptMembers)
    {
        if (maxPerOrder is < 1 || maxPerUserPerDay is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPerOrder), "A purchase limit is at least 1.");
        }

        HasOwnLimits = true;
        MaxQuantityPerOrder = maxPerOrder;
        MaxQuantityPerUserPerDay = maxPerUserPerDay;
        RequiresManualReview = requiresManualReview;
        ExemptMembersFromPurchaseLimits = exemptMembers;
    }

    public void InheritLimits()
    {
        HasOwnLimits = false;
        MaxQuantityPerOrder = null;
        MaxQuantityPerUserPerDay = null;
        RequiresManualReview = false;
        ExemptMembersFromPurchaseLimits = false;
    }

    /// <summary>Takes over everything another variant says about itself (a copy of it says the same).</summary>
    public void CopyContentFrom(ProductVariant other)
    {
        SetNames(other.NameEn, other.NameAr);
        SetDescriptions(other.DescriptionEn, other.DescriptionAr);
        SetAdditionalDescriptionAr(other.AdditionalDescriptionAr);
        SetImage(other.ImageUrl);
        SetCategory(other.CategoryId);
        SetCategories(other.HasOwnCategories ? other.Categories.Select(c => c.CategoryId) : null);
        SetCollections(other.HasOwnCollections ? other.Collections.Select(c => c.CollectionId) : null);
        foreach (var filter in other.Filters)
        {
            SetFilter(filter.FilterId, other.FilterValues.Where(v => v.FilterId == filter.FilterId).Select(v => v.FilterValueId));
        }

        if (other.HasOwnLimits)
        {
            SetLimits(other.MaxQuantityPerOrder, other.MaxQuantityPerUserPerDay, other.RequiresManualReview, other.ExemptMembersFromPurchaseLimits);
        }
        else
        {
            InheritLimits();
        }
    }

    private static string? Own(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>Links that stay are the same rows, so nothing is deleted and added again for no reason.</summary>
    private static void Sync<T>(List<T> links, IEnumerable<Guid>? ids, Func<T, Guid> idOf, Func<Guid, T> create)
    {
        var wanted = ids?.Distinct().ToList() ?? [];
        links.RemoveAll(l => !wanted.Contains(idOf(l)));
        links.AddRange(wanted.Where(id => links.All(l => idOf(l) != id)).Select(create).ToList());
    }
}

public sealed class VariantCategory : IVariantPart
{
    private VariantCategory()
    {
    }

    internal VariantCategory(Guid variantId, Guid categoryId) => (VariantId, CategoryId) = (variantId, categoryId);

    public Guid VariantId { get; private set; }

    public Guid CategoryId { get; private set; }
}

public sealed class VariantCollectionItem : IVariantPart
{
    private VariantCollectionItem()
    {
    }

    internal VariantCollectionItem(Guid variantId, Guid collectionId) => (VariantId, CollectionId) = (variantId, collectionId);

    public Guid VariantId { get; private set; }

    public Guid CollectionId { get; private set; }
}

/// <summary>Says the variant has its own answer for a filter; the answer itself is in <see cref="VariantFilterValue"/>.</summary>
public sealed class VariantFilter : IVariantPart
{
    private VariantFilter()
    {
    }

    internal VariantFilter(Guid variantId, Guid filterId) => (VariantId, FilterId) = (variantId, filterId);

    public Guid VariantId { get; private set; }

    public Guid FilterId { get; private set; }
}

public sealed class VariantFilterValue : IVariantPart
{
    private VariantFilterValue()
    {
    }

    internal VariantFilterValue(Guid variantId, Guid filterId, Guid filterValueId) =>
        (VariantId, FilterId, FilterValueId) = (variantId, filterId, filterValueId);

    public Guid VariantId { get; private set; }

    public Guid FilterId { get; private set; }

    public Guid FilterValueId { get; private set; }
}
