using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HAMBOX.Domain.Entities;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Collections;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.Images;
using HAMBOX.Modules.Catalog.Domain.Instructions;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Navigation;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Suppliers.Domain.Suppliers;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace HAMBOX.Modules.Catalog.Infrastructure.History;

/// <summary>
/// A property that names another record. Owned: the record is part of the one it names, not merely using it. Loose: it may name
/// something that is gone, so it is only used to show a name and never stands in the way of a restore.
/// </summary>
internal sealed record HistoryReference(Type Dependent, string Property, Type Principal, bool Owned, bool Loose = false);

/// <summary>
/// Which records the history covers. It is a list of what is in, so stock never slips into it: digital codes, batches,
/// reservations and orders are not here, and restoring can therefore never touch them.
/// </summary>
internal static class CatalogHistoryModel
{
    public static readonly IReadOnlyDictionary<string, Type> Types = new[]
    {
        typeof(Product), typeof(ProductVariant), typeof(ProductVariantOption), typeof(ProductOptionGroup), typeof(ProductOption),
        typeof(ProductPlan), typeof(ProductCategory), typeof(ProductCollectionItem), typeof(ProductImage), typeof(ProductInstructions),
        typeof(ProductFilterValue), typeof(Category), typeof(CategoryFacetSetting), typeof(ProductCollection), typeof(FilterDefinition),
        typeof(FilterValue), typeof(VariantCategory), typeof(VariantCollectionItem), typeof(VariantFilter), typeof(VariantFilterValue), typeof(OptionGroupTemplate), typeof(OptionGroupTemplateOption), typeof(OptionDescriptionTemplate),
        typeof(SupplierProductMapping), typeof(StoreMenuItem),
    }.ToDictionary(t => t.Name);

    /// <summary>Bookkeeping, values worked out from others, and stock counters that sales move.</summary>
    private static readonly HashSet<string> Ignored =
    [
        "RowVersion", nameof(BaseEntity.ModifiedOnUtc), nameof(IAuditable.ModifiedBy),
        nameof(Product.LastEditedByUserId), nameof(Product.LastEditedByName), nameof(Product.LastEditedOnUtc),
        nameof(Product.StockQuantity), nameof(Product.ReservedQuantity), nameof(Category.EffectiveImageUrl),
    ];

    /// <summary>Kept in full snapshots, but never a reason to say a record was edited.</summary>
    public static readonly HashSet<string> Stamps = [nameof(BaseEntity.CreatedOnUtc), nameof(IAuditable.CreatedBy), nameof(ISoftDeletable.DeletedOnUtc)];

    public static readonly IReadOnlyList<HistoryReference> References =
    [
        new(typeof(Product), nameof(Product.CategoryId), typeof(Category), false),
        new(typeof(Product), nameof(Product.MovedToProductId), typeof(Product), false),
        new(typeof(ProductVariant), nameof(ProductVariant.ProductId), typeof(Product), true),
        new(typeof(ProductVariant), nameof(ProductVariant.PlanId), typeof(ProductPlan), false),
        new(typeof(ProductVariant), nameof(ProductVariant.CategoryId), typeof(Category), false),
        new(typeof(VariantCategory), nameof(VariantCategory.VariantId), typeof(ProductVariant), true),
        new(typeof(VariantCategory), nameof(VariantCategory.CategoryId), typeof(Category), false),
        new(typeof(VariantCollectionItem), nameof(VariantCollectionItem.VariantId), typeof(ProductVariant), true),
        new(typeof(VariantCollectionItem), nameof(VariantCollectionItem.CollectionId), typeof(ProductCollection), false),
        new(typeof(VariantFilter), nameof(VariantFilter.VariantId), typeof(ProductVariant), true),
        new(typeof(VariantFilter), nameof(VariantFilter.FilterId), typeof(FilterDefinition), false),
        new(typeof(VariantFilterValue), nameof(VariantFilterValue.VariantId), typeof(ProductVariant), true),
        new(typeof(VariantFilterValue), nameof(VariantFilterValue.FilterId), typeof(FilterDefinition), false),
        new(typeof(VariantFilterValue), nameof(VariantFilterValue.FilterValueId), typeof(FilterValue), false),
        new(typeof(ProductVariantOption), nameof(ProductVariantOption.VariantId), typeof(ProductVariant), true),
        new(typeof(ProductVariantOption), nameof(ProductVariantOption.OptionId), typeof(ProductOption), false),
        new(typeof(ProductOptionGroup), nameof(ProductOptionGroup.ProductId), typeof(Product), true),
        new(typeof(ProductOptionGroup), nameof(ProductOptionGroup.ParentOptionId), typeof(ProductOption), true),
        new(typeof(ProductOption), nameof(ProductOption.OptionGroupId), typeof(ProductOptionGroup), true),
        new(typeof(ProductPlan), nameof(ProductPlan.ProductId), typeof(Product), true),
        new(typeof(ProductCategory), nameof(ProductCategory.ProductId), typeof(Product), true),
        new(typeof(ProductCategory), nameof(ProductCategory.CategoryId), typeof(Category), false),
        new(typeof(ProductCollectionItem), nameof(ProductCollectionItem.ProductId), typeof(Product), true),
        new(typeof(ProductCollectionItem), nameof(ProductCollectionItem.CollectionId), typeof(ProductCollection), false),
        new(typeof(ProductImage), nameof(ProductImage.ProductId), typeof(Product), true),
        new(typeof(ProductInstructions), nameof(ProductInstructions.ProductId), typeof(Product), true),
        new(typeof(ProductInstructions), nameof(ProductInstructions.VariantId), typeof(ProductVariant), true),
        new(typeof(ProductFilterValue), nameof(ProductFilterValue.ProductId), typeof(Product), true),
        new(typeof(ProductFilterValue), nameof(ProductFilterValue.FilterId), typeof(FilterDefinition), false),
        new(typeof(ProductFilterValue), nameof(ProductFilterValue.FilterValueId), typeof(FilterValue), false),
        new(typeof(Category), nameof(Category.ParentId), typeof(Category), false),
        new(typeof(CategoryFacetSetting), nameof(CategoryFacetSetting.CategoryId), typeof(Category), true),
        new(typeof(ProductCollection), nameof(ProductCollection.ParentId), typeof(ProductCollection), false),
        new(typeof(StoreMenuItem), nameof(StoreMenuItem.ParentId), typeof(StoreMenuItem), true),
        new(typeof(StoreMenuItem), nameof(StoreMenuItem.CategoryId), typeof(Category), false, Loose: true),
        new(typeof(FilterValue), nameof(FilterValue.FilterId), typeof(FilterDefinition), true),
        new(typeof(OptionGroupTemplateOption), nameof(OptionGroupTemplateOption.TemplateId), typeof(OptionGroupTemplate), true),
        new(typeof(SupplierProductMapping), nameof(SupplierProductMapping.InternalProductId), typeof(Product), true),
        new(typeof(SupplierProductMapping), nameof(SupplierProductMapping.InternalProductVariantId), typeof(ProductVariant), true),
    ];

    /// <summary>The references a restore must respect.</summary>
    public static readonly IReadOnlyList<HistoryReference> Binding = References.Where(r => !r.Loose).ToList();

    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static bool Covers(Type type) => Types.TryGetValue(type.Name, out var known) && known == type;

    public static IEnumerable<IProperty> Properties(IEntityType type) => type.GetProperties().Where(p => !Ignored.Contains(p.Name));

    public static string Key(EntityEntry entry) =>
        string.Join(':', entry.Metadata.FindPrimaryKey()!.Properties.Select(p => ((Guid)entry.Property(p.Name).CurrentValue!).ToString("D")));

    /// <summary>A value as history stores it. Money is rounded as its column will round it, so it compares equal when read back.</summary>
    public static JsonNode? ToJson(IProperty property, object? value) => value switch
    {
        null => null,
        decimal number => JsonValue.Create(Math.Round(number, property.GetScale() ?? 2, MidpointRounding.AwayFromZero) + 0.00m),
        _ => JsonSerializer.SerializeToNode(value, property.ClrType, Json),
    };

    public static object? FromJson(IProperty property, JsonNode? value) => value?.Deserialize(property.ClrType, Json);

    public static bool Same(IProperty property, JsonNode? left, JsonNode? right) =>
        Equals(FromJson(property, left), FromJson(property, right)) || JsonNode.DeepEquals(left, right);

    public static string Write(JsonObject values) => values.ToJsonString(Json);

    public static JsonObject Read(string? json) => string.IsNullOrEmpty(json) ? [] : JsonNode.Parse(json)!.AsObject();
}
