using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;

namespace HAMBOX.Modules.Catalog.Application.Services;

/// <summary>What limits a purchase: the variant's own rules, or its product's.</summary>
public sealed record EffectiveLimits(int? PerOrder, int? PerUserPerDay, bool RequiresManualReview, bool ExemptMembers);

/// <summary>
/// The one place that decides what a variant is called and which value applies to it. A variant's own value wins; otherwise the
/// product's current value is used, so nothing has to be copied when the product changes.
/// </summary>
public static class VariantContent
{
    /// <summary>The options a variant is made of, in the order the groups and options are shown.</summary>
    public static List<ProductOption> OrderedOptions(ProductVariant variant, IReadOnlyCollection<ProductOptionGroup> groups)
    {
        var chosen = variant.SelectedOptions.Select(o => o.OptionId).ToHashSet();
        var result = new List<ProductOption>();
        var children = groups.ToLookup(g => g.ParentOptionId);

        // A group that belongs to an option comes right after that option.
        void Walk(Guid? parent)
        {
            foreach (var option in children[parent].OrderBy(g => g.SortOrder).SelectMany(g => g.Options.OrderBy(o => o.SortOrder)).Where(o => chosen.Contains(o.Id)))
            {
                result.Add(option);
                Walk(option.Id);
            }
        }

        Walk(null);
        return result;
    }

    public static string NameEn(ProductVariant variant, Product product, IReadOnlyCollection<ProductOptionGroup> groups) =>
        variant.NameEn ?? Compose(product.NameEn, OrderedOptions(variant, groups).Select(o => o.Label));

    /// <summary>An option without an Arabic label keeps its English one, so no part of the name goes missing.</summary>
    public static string NameAr(ProductVariant variant, Product product, IReadOnlyCollection<ProductOptionGroup> groups) =>
        variant.NameAr ?? Compose(
            string.IsNullOrWhiteSpace(product.NameAr) ? product.NameEn : product.NameAr,
            OrderedOptions(variant, groups).Select(o => string.IsNullOrWhiteSpace(o.LabelAr) ? o.Label : o.LabelAr!));

    public static string Compose(string productName, IEnumerable<string> labels) =>
        string.Join(" - ", labels.Prepend(productName).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));

    public static EffectiveLimits Limits(ProductVariant? variant, Product product) => variant is { HasOwnLimits: true }
        ? new(variant.MaxQuantityPerOrder, variant.MaxQuantityPerUserPerDay, variant.RequiresManualReview, variant.ExemptMembersFromPurchaseLimits)
        : new(product.MaxQuantityPerOrder, product.MaxQuantityPerUserPerDay, product.RequiresManualReview, product.ExemptMembersFromPurchaseLimits);
}
