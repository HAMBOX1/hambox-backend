using System.Text.Json.Nodes;
using HAMBOX.Application.Abstractions;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Collections;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Navigation;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Catalog.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Infrastructure.History;

/// <summary>Shows a recorded value to a person: an id becomes the name of what it points at.</summary>
internal sealed class CatalogHistoryNames
{
    /// <summary>Shown instead of a cost to someone who may not see costs.</summary>
    private const string Hidden = "•••";

    private static readonly HashSet<string> Costs = ["CostPrice", "BuyingPrice", "MarginPercentOverride"];

    private readonly Dictionary<Guid, string> _names = [];
    private bool _showCosts;

    public static async Task<CatalogHistoryNames> LoadAsync(
        CatalogDbContext db, ICurrentUserPermissions permissions, IEnumerable<(Type Type, string Property, JsonNode? Value)> values, CancellationToken cancellationToken)
    {
        var result = new CatalogHistoryNames { _showCosts = permissions.Has("Catalog.Inventory.ViewCosts") };
        var wanted = values
            .Where(v => v.Value is not null)
            .Select(v => (Principal: PrincipalOf(v.Type, v.Property), v.Value))
            .Where(v => v.Principal is not null)
            .Select(v => (Principal: v.Principal!, Id: Guid.Parse(v.Value!.ToString())))
            .Distinct().ToList();
        foreach (var group in wanted.GroupBy(w => w.Principal))
        {
            foreach (var ids in group.Select(w => w.Id).Chunk(1000))
            {
                var query = group.Key.Name switch
                {
                    nameof(Product) => db.Products.IgnoreQueryFilters().Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, Name = x.NameEn }),
                    nameof(ProductVariant) => db.ProductVariants.IgnoreQueryFilters().Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, Name = x.Sku }),
                    nameof(Category) => db.Categories.IgnoreQueryFilters().Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, Name = x.NameEn }),
                    nameof(ProductCollection) => db.ProductCollections.IgnoreQueryFilters().Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, x.Name }),
                    nameof(ProductOption) => db.ProductOptions.Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, Name = x.Label }),
                    nameof(ProductOptionGroup) => db.ProductOptionGroups.Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, Name = x.DisplayName }),
                    nameof(ProductPlan) => db.ProductPlans.Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, x.Name }),
                    nameof(StoreMenuItem) => db.StoreMenuItems.Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, Name = x.LabelEn ?? x.LabelAr ?? "" }),
                    nameof(FilterDefinition) => db.FilterDefinitions.Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, Name = x.NameEn }),
                    nameof(FilterValue) => db.FilterValues.Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, Name = x.LabelEn }),
                    _ => null,
                };
                foreach (var row in query is null ? [] : await query.ToListAsync(cancellationToken))
                {
                    result._names[row.Id] = row.Name;
                }
            }
        }

        return result;
    }

    public string? Show(Type type, string property, JsonNode? value)
    {
        if (value is not null && !_showCosts && Costs.Contains(property))
        {
            return Hidden;
        }

        var text = value?.ToString();
        return text is not null && PrincipalOf(type, property) is not null && Guid.TryParse(text, out var id) && _names.TryGetValue(id, out var name) ? name : text;
    }

    private static Type? PrincipalOf(Type type, string property) =>
        CatalogHistoryModel.References.FirstOrDefault(r => r.Dependent == type && r.Property == property)?.Principal;
}
