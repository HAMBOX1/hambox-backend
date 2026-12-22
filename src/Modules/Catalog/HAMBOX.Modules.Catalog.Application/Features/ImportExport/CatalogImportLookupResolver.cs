using HAMBOX.Modules.Catalog.Application.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Application.Features.ImportExport;

/// <summary>
/// Normalizes a category value that may be its canonical <c>Slug</c> (old templates, hand-typed), its friendly
/// <c>NameEn</c> (the template's dropdown shows names) or a path of names ("Xbox &gt; Subscriptions &gt; Game Pass", as the
/// client's Products sheet writes it) back to the canonical slug, before <see cref="CatalogImportMatcher.BuildPlanAsync"/>
/// runs. A path that does not exist is left as typed, so the matcher reports it — unless the admin approved creating it
/// (a <see cref="CatalogImportCorrection.CreateNew"/> correction), when each missing segment becomes a new, inactive category.
/// Collections need no equivalent step — their dedupe key already is the friendly <c>Name</c> (see <see cref="CatalogDedupeKeys.Collection"/>).
/// Runs after <see cref="CatalogImportCorrectionApplier"/> so a "create new category" correction's
/// synthetic row is already in <paramref name="package"/> and resolves correctly.
/// </summary>
public static class CatalogImportLookupResolver
{
    /// <summary>Where a new product with a blank category goes — created as "Uncategorized" by <see cref="CatalogImportMatcher"/> the first time it's needed.</summary>
    public const string DefaultCategorySlug = "uncategorized";

    private const char PathSeparator = '>';

    public static async Task<ParsedCatalogPackage> ResolveAsync(
        ParsedCatalogPackage package, ICatalogDbContext db, CancellationToken cancellationToken,
        IReadOnlyList<CatalogImportCorrection>? corrections = null)
    {
        var existingCategories = await db.Categories.AsNoTracking()
            .Select(c => new { c.Id, c.Slug, c.NameEn, c.ParentId })
            .ToListAsync(cancellationToken);

        var nameToSlug = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var takenSlugs = new HashSet<string>(existingCategories.Select(c => c.Slug), StringComparer.OrdinalIgnoreCase);
        var childByName = new Dictionary<(string Parent, string Name), string>(PathKeyComparer.Instance);
        var slugById = existingCategories.ToDictionary(c => c.Id, c => c.Slug);
        var sharedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var category in existingCategories)
        {
            // Two categories may share a name (Xbox > Games, PlayStation > Games): the bare name then means neither.
            if (!nameToSlug.TryAdd(category.NameEn, category.Slug))
            {
                sharedNames.Add(category.NameEn);
            }

            var parent = category.ParentId is { } parentId ? slugById.GetValueOrDefault(parentId, string.Empty) : string.Empty;
            childByName[(parent, category.NameEn)] = category.Slug;
        }

        foreach (var name in sharedNames)
        {
            nameToSlug.Remove(name);
        }

        var approved = (corrections ?? [])
            .Where(c => c.CreateNew && c.Column is "CategorySlug" or "AdditionalCategorySlugs" or "ParentSlug")
            .Select(c => c.ToValue.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var category in package.Categories)
        {
            if (!string.IsNullOrWhiteSpace(category.NameEn) && !string.IsNullOrWhiteSpace(category.Slug))
            {
                nameToSlug[category.NameEn] = category.Slug;
                takenSlugs.Add(category.Slug);
                childByName[(category.ParentSlug ?? string.Empty, category.NameEn)] = category.Slug;
            }
        }

        var created = new List<ParsedCategoryRow>();

        string Resolve(string value) =>
            string.IsNullOrWhiteSpace(value) || takenSlugs.Contains(value) ? value : nameToSlug.GetValueOrDefault(value, value);

        string ResolvePath(string value)
        {
            if (!value.Contains(PathSeparator))
            {
                return Resolve(value);
            }

            var parent = string.Empty;
            foreach (var segment in value.Split(PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!childByName.TryGetValue((parent, segment), out var slug))
                {
                    if (!approved.Contains(value.Trim()))
                    {
                        return value;
                    }

                    slug = CatalogSlug.Unique(segment, parent.Length == 0 ? null : parent, takenSlugs);
                    created.Add(new ParsedCategoryRow(0, slug, segment, null, parent.Length == 0 ? null : parent, false, null));
                    childByName[(parent, segment)] = slug;
                    nameToSlug.TryAdd(segment, slug);
                }

                parent = slug;
            }

            return parent;
        }

        var categories = package.Categories
            .Select(c => string.IsNullOrWhiteSpace(c.ParentSlug) ? c : c with { ParentSlug = ResolvePath(c.ParentSlug) })
            .ToList();

        var products = package.Products
            .Select(p => p with
            {
                CategorySlug = ResolvePath(p.CategorySlug ?? string.Empty),
                AdditionalCategorySlugs = p.AdditionalCategorySlugs.Select(ResolvePath).ToList(),
            })
            .ToList();

        var variants = package.Variants
            .Select(v => v.Content is not { } content || (content.CategorySlug is null && content.AdditionalCategorySlugs is null) ? v : v with
            {
                Content = content with
                {
                    CategorySlug = content.CategorySlug is { } own ? ResolvePath(own) : null,
                    AdditionalCategorySlugs = content.AdditionalCategorySlugs?.Select(ResolvePath).ToList(),
                },
            })
            .ToList();

        return package with { Categories = [.. categories, .. created], Products = products, Variants = variants };
    }

    private sealed class PathKeyComparer : IEqualityComparer<(string Parent, string Name)>
    {
        public static readonly PathKeyComparer Instance = new();

        public bool Equals((string Parent, string Name) x, (string Parent, string Name) y) =>
            string.Equals(x.Parent, y.Parent, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Parent, string Name) obj) =>
            HashCode.Combine(obj.Parent.ToUpperInvariant(), obj.Name.ToUpperInvariant());
    }
}
