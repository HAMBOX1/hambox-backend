using System.Globalization;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.Products;
using HAMBOX.Modules.Catalog.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Catalog.Application.Features.ImportExport;

/// <summary>What the caller may do and convert with. The default is staff who see costs, working in US dollars.</summary>
public sealed record CatalogPriceContext(bool AllowCosts = true, IReadOnlyDictionary<string, decimal>? Rates = null);

/// <summary>One price or sale date to save, in US dollars; null empties it.</summary>
public sealed record CatalogPriceTarget(string Field, decimal? Amount = null, DateTimeOffset? Date = null);

public static partial class CatalogImportMatcher
{
    /// <summary>The Pricing sheet: one line per variant SKU. Only what differs from the stored price is checked and saved, so an old price that today's rules would refuse does not block the rest of its row.</summary>
    private static async Task<List<CatalogImportPlanRow<ParsedPriceRow>>> PlanPricesAsync(
        ICatalogDbContext db, IReadOnlyList<ParsedPriceRow> rows, CatalogPriceContext context, List<string> warnings, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var bySku = (await db.ProductVariants.AsNoTracking()
                .Select(v => new { v.Sku, v.PriceOverride, v.CostPrice, v.MemberPrice, v.ComparePrice, v.SalePrice, v.SaleStartsOn, v.SaleEndsOn, v.ProductId })
                .Join(db.Products.AsNoTracking(), v => v.ProductId, p => p.Id, (v, p) => new { v, p.Price })
                .ToListAsync(cancellationToken))
            .ToDictionary(x => x.v.Sku, StringComparer.OrdinalIgnoreCase);
        var skusInFile = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var now = DateTimeOffset.UtcNow;
        var plan = new List<CatalogImportPlanRow<ParsedPriceRow>>();
        foreach (var row in rows)
        {
            var errors = new List<string>();
            var issues = new List<CatalogImportFieldIssue>();
            if (row.ParseError is not null)
            {
                errors.Add(row.ParseError);
            }

            var found = bySku.TryGetValue(row.Sku, out var match);
            if (row.Sku.Length > 0)
            {
                if (!found)
                {
                    errors.Add(Say($"Variant '{row.Sku}' was not found.", $"الخيار «{row.Sku}» غير موجود."));
                    issues.Add(new("SKU", row.Sku, "UnknownVariant"));
                }

                if (!skusInFile.Add(row.Sku))
                {
                    errors.Add(Say($"SKU '{row.Sku}' appears more than once in the file.", $"كود SKU «{row.Sku}» مكرر في الملف."));
                }
            }

            var isUsd = row.Currency.Equals("USD", StringComparison.OrdinalIgnoreCase);
            var rate = isUsd ? 1m : context.Rates?.GetValueOrDefault(row.Currency.ToUpperInvariant()) ?? 0m;
            if (!PriceCurrencies.Contains(row.Currency, StringComparer.OrdinalIgnoreCase))
            {
                errors.Add(Say($"Currency must be one of {string.Join(", ", PriceCurrencies)}.", $"يجب أن تكون العملة إحدى هذه: {string.Join(", ", PriceCurrencies)}."));
            }
            else if (rate <= 0)
            {
                errors.Add(Say($"There is no exchange rate for {row.Currency}, so these prices cannot be converted to USD.", $"لا يوجد سعر صرف للعملة {row.Currency}، لذلك لا يمكن تحويل هذه الأسعار إلى الدولار."));
            }

            if (!context.AllowCosts && (row.CostPrice is not null || CatalogImportText.Names(row.ClearFields, "Cost Price", "CostPrice")))
            {
                errors.Add(Say("You do not have permission to see costs, so the Cost Price column must be left blank.", "ليست لديك صلاحية رؤية التكلفة، لذلك اترك عمود Cost Price فارغًا."));
            }

            if (CatalogImportText.Names(row.ClearFields, "Normal Price", "NormalPrice"))
            {
                errors.Add(Say("The Normal Price cannot be cleared: a variant without one cannot be sold.", "لا يمكن مسح Normal Price: الخيار بلا سعر لا يمكن بيعه."));
            }

            if (errors.Count > 0 || match is null)
            {
                plan.Add(new(row, CatalogImportRowStatus.Invalid, null, errors, issues));
                continue;
            }

            var current = match.v;
            var changes = new List<CatalogImportChange>();
            var targets = new List<CatalogPriceTarget>();
            decimal? Usd(decimal? amount) => amount is { } value ? decimal.Round(value / rate, 2) : null;

            // The new amount, or null when the row leaves this price alone.
            decimal? Amount(string field, string label, decimal? given, decimal? stored, bool zeroAllowed)
            {
                if (given is null)
                {
                    if (stored is not null && CatalogImportText.Names(row.ClearFields, label, field))
                    {
                        changes.Add(new(field, Money(stored), null));
                        targets.Add(new(field));
                    }

                    return null;
                }

                var usd = Usd(given);
                if (usd == stored)
                {
                    return null;
                }

                if (zeroAllowed ? usd < 0 : usd <= 0)
                {
                    errors.Add(zeroAllowed ? Say($"{label} must not be negative.", $"لا يمكن أن يكون {label} سالبًا.") : Say($"{label} must be greater than zero{(isUsd ? string.Empty : " after it is converted to USD")}.", $"يجب أن يكون {label} أكبر من صفر{(isUsd ? string.Empty : " بعد تحويله إلى الدولار")}."));
                }
                else if (usd > ProductPublishGuard.MaxPrice)
                {
                    errors.Add(Say($"{label} must be {ProductPublishGuard.MaxPrice:N0} or less.", $"يجب ألا يزيد {label} على {ProductPublishGuard.MaxPrice:N0}."));
                }

                changes.Add(new(field, Money(stored), isUsd ? Money(usd) : $"{Money(usd)} ({Money(given)} {row.Currency.ToUpperInvariant()})"));
                targets.Add(new(field, usd));
                return usd;
            }

            void Date(string field, DateTimeOffset? after, DateTimeOffset? before)
            {
                if (after != before)
                {
                    changes.Add(new(field, Moment(before), Moment(after)));
                    targets.Add(new(field, Date: after));
                }
            }

            Amount("CostPrice", "Cost Price", row.CostPrice, current.CostPrice, zeroAllowed: true);

            // A variant without a price of its own sells at the product's, which is what the export writes for it.
            var sellsAt = current.PriceOverride ?? match.Price;
            var newNormal = Amount("NormalPrice", "Normal Price", row.NormalPrice, sellsAt, zeroAllowed: false);
            Amount("ElitePrice", "Elite Price", row.ElitePrice, current.MemberPrice, zeroAllowed: false);
            Amount("CompareAtPrice", "Compare-at Price", row.CompareAtPrice, current.ComparePrice, zeroAllowed: false);

            var newSale = Amount("SalePrice", "Sale Price", row.SalePrice, current.SalePrice, zeroAllowed: false);
            var saleEnded = targets.Exists(t => t is { Field: "SalePrice", Amount: null });
            var sale = saleEnded ? null : newSale ?? current.SalePrice;
            DateTimeOffset? start = null;
            DateTimeOffset? end = null;
            if (sale is not null)
            {
                // A blank date keeps the sale's own; ClearFields is how to leave that side open.
                start = row.SaleStart is { } from ? (CatalogSaleWindow.SameStart(current.SaleStartsOn, from) ? current.SaleStartsOn : CatalogSaleWindow.ReadStart(from))
                    : CatalogImportText.Names(row.ClearFields, "Sale Start", "SaleStart") ? null : current.SaleStartsOn;
                end = row.SaleEnd is { } to ? (CatalogSaleWindow.SameEnd(current.SaleEndsOn, to) ? current.SaleEndsOn : CatalogSaleWindow.ReadEnd(to))
                    : CatalogImportText.Names(row.ClearFields, "Sale End", "SaleEnd") ? null : current.SaleEndsOn;
                if (newSale is not null && row.SaleEnd is null && end < now)
                {
                    errors.Add(Say($"The sale ended on {end.Value.UtcDateTime:yyyy-MM-dd}, so this Sale Price would not apply. Give a new Sale End, or name Sale End in ClearFields.", $"انتهى التخفيض في {end.Value.UtcDateTime:yyyy-MM-dd}، لذلك لن يُطبَّق Sale Price هذا. اكتب Sale End جديدًا، أو اكتب Sale End في عمود ClearFields."));
                }
            }
            else if (!saleEnded && (row.SaleStart is not null || row.SaleEnd is not null))
            {
                warnings.Add(Say($"SKU '{row.Sku}': sale dates were ignored because there is no Sale Price.", $"كود SKU «{row.Sku}»: تم تجاهل تواريخ التخفيض لأنه لا يوجد Sale Price."));
            }

            var datesBefore = changes.Count;
            Date("SaleStart", start, current.SaleStartsOn);
            Date("SaleEnd", end, current.SaleEndsOn);
            if (changes.Count > datesBefore && start is { } s && end is { } e && e < s)
            {
                errors.Add(Say("Sale End must not be before Sale Start.", "لا يمكن أن يكون Sale End قبل Sale Start."));
            }

            if (errors.Count == 0 && sale is { } salePrice && salePrice >= (newNormal ?? sellsAt))
            {
                if (newSale is not null || changes.Count > datesBefore)
                {
                    errors.Add(Say($"Sale Price must be lower than the Normal Price ({Money(newNormal ?? sellsAt)}).", $"يجب أن يكون Sale Price أقل من Normal Price ({Money(newNormal ?? sellsAt)})."));
                }
                else if (newNormal is not null && !(end < now))
                {
                    errors.Add(Say($"Normal Price would not be above the current sale price ({Money(salePrice)}). Give a lower Sale Price too, or end the sale first.", $"لن يكون Normal Price أعلى من سعر التخفيض الحالي ({Money(salePrice)}). اكتب Sale Price أقل أيضًا، أو أنهِ التخفيض أولًا."));
                }
            }

            plan.Add(errors.Count > 0
                ? new(row, CatalogImportRowStatus.Invalid, null, errors, issues)
                : new(row with { Targets = targets }, StatusOf(true, changes), null, [], [], changes));
        }

        return plan;
    }

    private static string? Money(decimal? amount) => amount?.ToString("0.00", CultureInfo.InvariantCulture);

    private static string? Moment(DateTimeOffset? at) => at?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}
