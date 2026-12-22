namespace HAMBOX.Application.Variants;

/// <summary>
/// Lets Catalog keep Commerce's operational rows (open cart lines, back-in-stock alerts, rewards, the variant's own business
/// prices, open quotes) pointing at the product a variant now belongs to. Order history is deliberately left untouched. Lives in
/// BuildingBlocks for the same reason as <see cref="ICommerceVariantUsageProvider"/>.
/// </summary>
public interface ICommerceVariantRelocator
{
    /// <summary>Re-points the variant's rows at <paramref name="newProductId"/>. Idempotent.</summary>
    Task MoveVariantAsync(Guid variantId, Guid newProductId, CancellationToken cancellationToken = default);

    /// <summary>What is agreed for whole products, and so does not come along with a variant that leaves them.</summary>
    Task<IReadOnlyDictionary<Guid, ProductTerms>> GetTermsAsync(IReadOnlyCollection<Guid> productIds, CancellationToken cancellationToken = default);
}

/// <param name="PlanIds">Only members of these plans may buy the product. Empty: anyone.</param>
/// <param name="BusinessPrices">Active business prices for the whole product.</param>
/// <param name="Rules">Promotions and Stars rules that name the product.</param>
public sealed record ProductTerms(IReadOnlyList<Guid> PlanIds, int BusinessPrices, int Rules)
{
    public static readonly ProductTerms None = new([], 0, 0);
}
