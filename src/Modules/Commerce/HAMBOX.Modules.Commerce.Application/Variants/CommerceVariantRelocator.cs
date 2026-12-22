using HAMBOX.Application.Variants;
using HAMBOX.Modules.Commerce.Application.Abstractions;
using HAMBOX.Modules.Commerce.Domain.Account;
using HAMBOX.Modules.Commerce.Domain.Business;
using HAMBOX.Modules.Commerce.Domain.Promotions;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Commerce.Application.Variants;

internal sealed class CommerceVariantRelocator(ICommerceDbContext dbContext) : ICommerceVariantRelocator
{
    public async Task MoveVariantAsync(Guid variantId, Guid newProductId, CancellationToken cancellationToken = default)
    {
        await dbContext.CartItems
            .Where(c => c.ProductVariantId == variantId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ProductId, newProductId), cancellationToken);

        await dbContext.CustomerAlertSubscriptions
            .Where(a => a.VariantId == variantId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.ProductId, newProductId), cancellationToken);

        // Each of these is only used while the product it names is the variant's own, so left behind it would silently stop working.
        await dbContext.RewardItems
            .Where(r => r.ProductVariantId == variantId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ProductId, newProductId), cancellationToken);

        await dbContext.BusinessPrices
            .Where(p => p.ProductVariantId == variantId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.ProductId, newProductId), cancellationToken);

        var openQuotes = dbContext.BusinessQuotes
            .Where(q => q.Status == BusinessQuoteStatus.Draft || q.Status == BusinessQuoteStatus.Sent || q.Status == BusinessQuoteStatus.Accepted)
            .Select(q => q.Id);
        await dbContext.BusinessQuotes.SelectMany(q => q.Lines)
            .Where(l => l.ProductVariantId == variantId && openQuotes.Contains(l.QuoteId))
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.ProductId, newProductId), cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, ProductTerms>> GetTermsAsync(IReadOnlyCollection<Guid> productIds, CancellationToken cancellationToken = default)
    {
        var plans = (await dbContext.MembershipPlanProductAccess.AsNoTracking().Where(a => productIds.Contains(a.ProductId))
            .Select(a => new { a.ProductId, a.PlanId }).ToListAsync(cancellationToken)).ToLookup(a => a.ProductId, a => a.PlanId);
        var prices = (await dbContext.BusinessPrices.AsNoTracking().Where(p => p.IsActive && p.ProductVariantId == null && productIds.Contains(p.ProductId))
            .Select(p => p.ProductId).ToListAsync(cancellationToken)).ToLookup(id => id);
        var promotions = (await dbContext.PromotionTargets.AsNoTracking().Where(t => t.TargetType == PromotionTargetType.Product && productIds.Contains(t.TargetId))
            .Select(t => t.TargetId).ToListAsync(cancellationToken)).ToLookup(id => id);
        var stars = await dbContext.StarsEarnRules.AsNoTracking().ToListAsync(cancellationToken);

        return productIds.Distinct().ToDictionary(id => id, id => new ProductTerms(
            plans[id].Order().ToList(), prices[id].Count(),
            promotions[id].Count() + stars.Count(r => (r.Scope == StarsRuleScope.Product && r.ScopeId == id) || r.RequiredProductIds().Contains(id))));
    }
}
