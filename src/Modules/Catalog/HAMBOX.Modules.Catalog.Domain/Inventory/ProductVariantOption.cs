using HAMBOX.Domain.Entities;

namespace HAMBOX.Modules.Catalog.Domain.Inventory;

/// <summary>A row that is part of a variant and has no life without it.</summary>
public interface IVariantPart
{
    Guid VariantId { get; }
}

public sealed class ProductVariantOption : Entity, IVariantPart
{
    private ProductVariantOption()
    {
    }

    private ProductVariantOption(Guid variantId, Guid optionId)
        : base(Guid.NewGuid())
    {
        VariantId = variantId;
        OptionId = optionId;
    }

    public Guid VariantId { get; private set; }
    public Guid OptionId { get; private set; }

    public static ProductVariantOption Create(Guid variantId, Guid optionId) =>
        new(variantId, optionId);
}
