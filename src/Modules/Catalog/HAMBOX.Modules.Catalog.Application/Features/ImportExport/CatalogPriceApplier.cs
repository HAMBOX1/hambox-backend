using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Catalog.Application.Features.ImportExport;

public sealed record CatalogPriceApplyResult(int Updated, int Skipped, IReadOnlyList<string> Errors)
{
    /// <summary>The product of each row that found its variant.</summary>
    public IReadOnlyDictionary<object, Guid> Products { get; init; } = new Dictionary<object, Guid>();
}

/// <summary>
/// Saves the prices a Pricing sheet's plan settled (see <see cref="CatalogImportMatcher"/>): already in US dollars, already
/// checked, and only the ones that change.
/// </summary>
public static class CatalogPriceApplier
{
    public static async Task<CatalogPriceApplyResult> ApplyAsync(
        ICatalogDbContext db, IReadOnlyList<CatalogImportPlanRow<ParsedPriceRow>> prices, CancellationToken cancellationToken)
    {
        var errors = prices.Where(p => p.Status == CatalogImportRowStatus.Invalid)
            .Select(p => Say($"Price for '{p.Row.Sku}': {string.Join(' ', p.Errors)}", $"سعر «{p.Row.Sku}»: {string.Join(' ', p.Errors)}")).ToList();
        var updated = 0;
        var products = new Dictionary<object, Guid>(ReferenceEqualityComparer.Instance);
        foreach (var chunk in prices.Where(p => p.Status == CatalogImportRowStatus.Updated).Chunk(1000))
        {
            var skus = chunk.Select(p => p.Row.Sku).ToList();
            var variants = (await db.ProductVariants.Where(v => skus.Contains(v.Sku)).ToListAsync(cancellationToken))
                .ToDictionary(v => v.Sku, StringComparer.OrdinalIgnoreCase);
            foreach (var planRow in chunk)
            {
                if (!variants.TryGetValue(planRow.Row.Sku, out var variant))
                {
                    errors.Add(Say($"Price for '{planRow.Row.Sku}': the variant was not found.", $"سعر «{planRow.Row.Sku}»: الخيار غير موجود."));
                    continue;
                }

                var (sale, start, end) = (variant.SalePrice, variant.SaleStartsOn, variant.SaleEndsOn);
                foreach (var target in planRow.Row.Targets ?? [])
                {
                    switch (target.Field)
                    {
                        case "CostPrice": variant.SetCostPrice(target.Amount); break;
                        case "NormalPrice": variant.SetPriceOverride(target.Amount); break;
                        case "ElitePrice": variant.SetMemberPrice(target.Amount); break;
                        case "CompareAtPrice": variant.SetComparePrice(target.Amount); break;
                        case "SalePrice": sale = target.Amount; break;
                        case "SaleStart": start = target.Date; break;
                        case "SaleEnd": end = target.Date; break;
                    }
                }

                variant.SetSale(sale, start, end);
                updated++;
                products[planRow] = variant.ProductId;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return new CatalogPriceApplyResult(updated, prices.Count(p => p.Status == CatalogImportRowStatus.Duplicate), errors) { Products = products };
    }
}
