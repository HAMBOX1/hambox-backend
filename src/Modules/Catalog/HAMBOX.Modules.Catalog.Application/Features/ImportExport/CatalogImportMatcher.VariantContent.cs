using HAMBOX.Modules.Catalog.Application.Features.Inventory;
using HAMBOX.Modules.Catalog.Application.Services;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Catalog.Application.Features.ImportExport;

/// <summary>What a variant row says about the variant itself. Null (a blank cell) leaves a field as it is; an empty list means "none of its own".</summary>
/// <param name="OwnFields">The columns that are the variant's own. A name counts only when it is listed: the export writes the built name in the same column.</param>
public sealed record ParsedVariantContent(
    string? NameEn = null, string? NameAr = null, string? DescriptionEn = null, string? DescriptionAr = null, string? AdditionalDescriptionAr = null,
    string? CategorySlug = null, IReadOnlyList<string>? AdditionalCategorySlugs = null, IReadOnlyList<string>? CollectionNames = null,
    string? ImageUrl = null, IReadOnlyList<string>? OwnFields = null)
{
    /// <summary>Written in a list's cell for "this variant is in none", since a blank cell changes nothing.</summary>
    public const string None = "(none)";

    /// <summary>The columns a variant can have a value of its own in, as the Products sheet calls them.</summary>
    public static IReadOnlyList<string> OwnFieldsOf(ProductVariant variant) =>
    [
        .. variant.NameEn is null ? Array.Empty<string>() : ["NameEN"],
        .. variant.NameAr is null ? Array.Empty<string>() : ["NameAR"],
        .. variant.DescriptionEn is null ? Array.Empty<string>() : ["DescriptionEN"],
        .. variant.DescriptionAr is null ? Array.Empty<string>() : ["DescriptionAR"],
        .. variant.AdditionalDescriptionAr is null ? Array.Empty<string>() : ["AdditionalDescriptionAR"],
        .. variant.CategoryId is null ? Array.Empty<string>() : ["PrimaryCategory"],
        .. variant.HasOwnCategories ? ["AdditionalCategories"] : Array.Empty<string>(),
        .. variant.HasOwnCollections ? ["InternalCategories"] : Array.Empty<string>(),
        .. variant.ImageUrl is null ? Array.Empty<string>() : ["MainImageRef"],
        .. variant.HasOwnLimits ? [ParsedLimits.Field] : Array.Empty<string>(),
    ];
}

public static partial class CatalogImportMatcher
{
    private const int VariantNameMaxLength = 200;

    /// <summary>The variant's own values as they are stored now; null where it follows its product.</summary>
    private sealed record ExistingContent(
        string? NameEn, string? NameAr, string? DescriptionEn, string? DescriptionAr, string? AdditionalDescriptionAr, string? ImageUrl,
        string? CategorySlug, IReadOnlyList<string>? Categories, IReadOnlyList<string>? Collections, EffectiveLimits? Limits = null)
    {
        public static ExistingContent Empty { get; } = new(null, null, null, null, null, null, null, null, null);
    }

    /// <summary>What the variant follows where it says nothing, once the file's own parent row is applied.</summary>
    private sealed record InheritedContent(
        string? DescriptionEn, string? DescriptionAr, string? CategorySlug, IReadOnlyList<string> Categories, IReadOnlyList<string> Collections, EffectiveLimits Limits);

    private static InheritedContent Inherited(ParsedProductRow? row, ExistingProduct? product, PlanScope scope) => new(
        row?.DescriptionEn ?? product?.DescriptionEn,
        row?.DescriptionAr ?? product?.DescriptionAr,
        NullIfBlank(row?.CategorySlug) ?? (product is null ? null : scope.CategorySlugById.GetValueOrDefault(product.CategoryId)),
        row?.AdditionalCategorySlugs is { Count: > 0 } categories ? categories
            : product?.AdditionalCategoryIds.Select(id => scope.CategorySlugById.GetValueOrDefault(id, string.Empty)).ToList() ?? [],
        row?.CollectionNames is { Count: > 0 } collections ? collections
            : product?.CollectionIds.Select(id => scope.CollectionNameById.GetValueOrDefault(id, string.Empty)).ToList() ?? [],
        row?.NewLimits ?? product?.Limits ?? ParsedLimits.Unlimited);

    /// <summary>
    /// The limits of its own the row gives a variant; null for none. They come as a set: the first one a variant gets of its own
    /// takes the other three over from its product, or a manual review would be lost without a word.
    /// </summary>
    private static EffectiveLimits? LimitChanges(ParsedVariantRow row, EffectiveLimits? own, EffectiveLimits follows, List<CatalogImportChange> changes)
    {
        var start = CatalogImportText.Names(row.ClearFields, ParsedLimits.Field) ? null : own;
        var wanted = row.Limits?.On(start ?? follows);
        if (wanted is not null && start is null && wanted == follows && !CatalogImportText.Names(row.Content?.OwnFields, ParsedLimits.Field))
        {
            wanted = null; // what it follows anyway
        }

        var after = wanted ?? start;
        changes.AddRange(ParsedLimits.Changes(own, after));
        return after == own ? null : after;
    }

    private static void CheckVariantContent(ParsedVariantContent content, PlanScope scope, List<string> errors, List<CatalogImportFieldIssue> issues)
    {
        if (Lists(content, "NameEN"))
        {
            TooLong(errors, "NameEN", content.NameEn, VariantNameMaxLength);
        }

        if (Lists(content, "NameAR"))
        {
            TooLong(errors, "NameAR", content.NameAr, VariantNameMaxLength);
        }

        TooLong(errors, "AdditionalDescriptionAR", content.AdditionalDescriptionAr, AdditionalDescriptionMaxLength);
        if (content.CategorySlug is { } category && scope.CategoryProblem(category) is { } problem)
        {
            errors.Add(problem);
            issues.Add(new("CategorySlug", category, "UnknownCategory"));
        }

        foreach (var slug in content.AdditionalCategorySlugs ?? [])
        {
            if (scope.CategoryProblem(slug) is { } additionalProblem)
            {
                errors.Add(Say($"Additional category: {additionalProblem}", $"فئة إضافية: {additionalProblem}"));
                issues.Add(new("AdditionalCategorySlugs", slug, "UnknownCategory"));
            }
        }

        foreach (var name in content.CollectionNames ?? [])
        {
            if (scope.CollectionProblem(name) is { } collectionProblem)
            {
                errors.Add(collectionProblem);
                issues.Add(new("CollectionNames", name, "UnknownCollection"));
            }
        }

        if (!VariantContentHandlers.IsPicture(content.ImageUrl))
        {
            errors.Add(Say("MainImageRef: the picture's address is not valid.", "عمود MainImageRef: عنوان الصورة غير صحيح."));
        }
    }

    /// <summary>
    /// Keeps only the values that change the variant, so that what is previewed is what is saved. A value equal to what the variant
    /// follows stays "follows", unless the variant already has its own or the row lists the column in OwnFields.
    /// </summary>
    private static ParsedVariantContent? ContentChanges(
        ParsedVariantContent content, IReadOnlyList<string>? clear, ExistingContent own, InheritedContent inherited, List<CatalogImportChange> changes)
    {
        string? Text(string field, string? value, string? current, string? follows, bool html = false)
        {
            if (value is null || (current is null && !Lists(content, field) && CatalogImportText.Same(follows, value))
                || (current is not null && (html ? CatalogImportText.SameHtml(current, value) : CatalogImportText.Same(current, value))))
            {
                return null;
            }

            changes.Add(new(field, current, value));
            return value;
        }

        IReadOnlyList<string>? Many(string field, IReadOnlyList<string>? values, IReadOnlyList<string>? current, IReadOnlyList<string> follows)
        {
            static HashSet<string> Set(IEnumerable<string> items) => items.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (values is null || (current is null && !Lists(content, field) && Set(follows).SetEquals(values)) || (current is not null && Set(current).SetEquals(values)))
            {
                return null;
            }

            changes.Add(new(field, current is null ? null : string.Join("; ", current), values.Count == 0 ? ParsedVariantContent.None : string.Join("; ", values)));
            return values;
        }

        void Cleared(string field, object? current, params string[] names)
        {
            if (current is not null && CatalogImportText.Names(clear, names))
            {
                changes.Add(new(field, current as string ?? string.Join("; ", (IReadOnlyList<string>)current), null));
            }
        }

        var before = changes.Count;
        var result = new ParsedVariantContent(
            Lists(content, "NameEN") ? Text("NameEN", content.NameEn, own.NameEn, null) : null,
            Lists(content, "NameAR") ? Text("NameAR", content.NameAr, own.NameAr, null) : null,
            Text("DescriptionEN", content.DescriptionEn, own.DescriptionEn, inherited.DescriptionEn),
            Text("DescriptionAR", content.DescriptionAr, own.DescriptionAr, inherited.DescriptionAr),
            Text("AdditionalDescriptionAR", content.AdditionalDescriptionAr, own.AdditionalDescriptionAr, null, html: true),
            Text("PrimaryCategory", content.CategorySlug, own.CategorySlug, inherited.CategorySlug),
            Many("AdditionalCategories", content.AdditionalCategorySlugs, own.Categories, inherited.Categories),
            Many("InternalCategories", content.CollectionNames, own.Collections, inherited.Collections),
            Text("MainImageRef", content.ImageUrl, own.ImageUrl, null));
        var sets = changes.Count > before;
        Cleared("NameEN", own.NameEn, "Name");
        Cleared("NameAR", own.NameAr, "Name");
        Cleared("DescriptionEN", own.DescriptionEn, "Description");
        Cleared("DescriptionAR", own.DescriptionAr, "Description");
        Cleared("AdditionalDescriptionAR", own.AdditionalDescriptionAr, "AdditionalDescription");
        Cleared("PrimaryCategory", own.CategorySlug, "PrimaryCategory");
        Cleared("AdditionalCategories", own.Categories, "AdditionalCategories");
        Cleared("InternalCategories", own.Collections, "InternalCategories");
        Cleared("MainImageRef", own.ImageUrl, "MainImageRef");
        return sets ? result : null;
    }

    private static bool Lists(ParsedVariantContent content, string field) => CatalogImportText.Names(content.OwnFields, field);

    /// <summary>A name typed on a variant row that is neither the one built from its options nor listed as its own: it would be lost without a word.</summary>
    private static bool NameIsLost(ParsedVariantContent content, IEnumerable<string?> productNames, IReadOnlyList<string> optionValues)
    {
        if (string.IsNullOrWhiteSpace(content.NameEn) || Lists(content, "NameEN"))
        {
            return false;
        }

        var name = Fold(content.NameEn);
        return !productNames.OfType<string>().Any(p => Fold(VariantContent.Compose(p, optionValues)) == name || Fold(p) == name);
    }
}
