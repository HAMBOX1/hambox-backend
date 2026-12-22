using HAMBOX.Modules.Catalog.Application.Features.Products;
using HAMBOX.Modules.Catalog.Application.Services;
using HAMBOX.Modules.Catalog.Domain.Enums;

namespace HAMBOX.Modules.Catalog.Application.Features.BulkEdit;

/// <summary>What bulk edit can change, on which kind of record, and which values it takes.</summary>
public static class BulkEditFields
{
    public const string Status = "status";
    public const string Price = "price";
    public const string ComparePrice = "comparePrice";
    public const string CostPrice = "costPrice";
    public const string ElitePrice = "elitePrice";
    public const string SalePrice = "salePrice";
    public const string Margin = "margin";
    public const string LowStockThreshold = "lowStockThreshold";
    public const string Fulfillment = "fulfillment";
    public const string DeliveryCapacity = "deliveryCapacity";
    public const string VariantDescription = "variantDescription";
    public const string VariantDescriptionAr = "variantDescriptionAr";
    public const string SortOrder = "sortOrder";
    public const string Name = "name";
    public const string DescriptionEn = "descriptionEn";
    public const string DescriptionAr = "descriptionAr";
    public const string AdditionalDescriptionEn = "additionalDescriptionEn";
    public const string AdditionalDescriptionAr = "additionalDescriptionAr";
    public const string UsageInstructions = "usageInstructions";
    public const string Category = "category";
    public const string AdditionalCategories = "additionalCategories";
    public const string InternalCategories = "internalCategories";
    public const string Filter = "filter";
    public const string Badge = "badge";
    public const string MaxPerOrder = "maxPerOrder";
    public const string MaxPerDay = "maxPerDay";
    public const string ManualReview = "manualReview";
    public const string EliteExempt = "eliteExempt";

    /// <summary>Longest text one change may carry; names, badges and notes have their own, shorter limits.</summary>
    private const int MaxText = 20_000;

    private sealed record Field(BulkEditAction[] Products, BulkEditAction[] Variants, bool Costs = false);

    private static readonly BulkEditAction[] None = [];
    private static readonly BulkEditAction[] SetOnly = [BulkEditAction.Set];
    private static readonly BulkEditAction[] SetClear = [BulkEditAction.Set, BulkEditAction.Clear];
    private static readonly BulkEditAction[] Links = [BulkEditAction.Add, BulkEditAction.Remove, BulkEditAction.Replace];

    // What a variant follows its product for until it is given a value of its own.
    private static readonly BulkEditAction[] OwnValue = [BulkEditAction.Set, BulkEditAction.Inherit];
    private static readonly BulkEditAction[] OwnLinks = [.. Links, BulkEditAction.Inherit];
    private static readonly BulkEditAction[] OwnLimit = [.. SetClear, BulkEditAction.Inherit];
    private static readonly BulkEditAction[] PriceMoves =
        [BulkEditAction.Set, BulkEditAction.IncreasePercent, BulkEditAction.DecreasePercent, BulkEditAction.IncreaseAmount, BulkEditAction.DecreaseAmount];
    private static readonly BulkEditAction[] FromPrice = [BulkEditAction.Set, BulkEditAction.Clear, BulkEditAction.PercentOff];

    private static readonly Dictionary<string, Field> All = new()
    {
        [Status] = new([BulkEditAction.Activate, BulkEditAction.Deactivate, BulkEditAction.Archive, BulkEditAction.Restore],
            [BulkEditAction.Activate, BulkEditAction.Deactivate, BulkEditAction.Archive]),
        [Price] = new(PriceMoves, [.. PriceMoves, BulkEditAction.Inherit]),
        [ComparePrice] = new(None, FromPrice),
        [CostPrice] = new(None, [.. PriceMoves, BulkEditAction.Clear], Costs: true),
        [ElitePrice] = new(None, FromPrice),
        [SalePrice] = new(None, FromPrice),
        [Margin] = new(None, SetOnly, Costs: true),
        [LowStockThreshold] = new(None, SetOnly),
        [Fulfillment] = new(None, SetOnly),
        [DeliveryCapacity] = new(None, SetOnly),
        [VariantDescription] = new(None, SetClear),
        [VariantDescriptionAr] = new(None, SetClear),
        [SortOrder] = new(SetOnly, SetOnly),
        [Name] = new([BulkEditAction.Replace], [BulkEditAction.Replace, BulkEditAction.Inherit]),
        [DescriptionEn] = new(SetOnly, OwnValue),
        [DescriptionAr] = new(SetOnly, OwnValue),
        [AdditionalDescriptionEn] = new(SetClear, None),
        [AdditionalDescriptionAr] = new(SetClear, None),
        [UsageInstructions] = new(SetClear, None),
        [Category] = new(SetOnly, OwnValue),
        [AdditionalCategories] = new(Links, OwnLinks),
        [InternalCategories] = new(Links, OwnLinks),
        [Filter] = new(Links, OwnLinks),
        [Badge] = new(SetClear, None),
        [MaxPerOrder] = new(SetClear, OwnLimit),
        [MaxPerDay] = new(SetClear, OwnLimit),
        [ManualReview] = new(SetOnly, OwnValue),
        [EliteExempt] = new(SetOnly, OwnValue),
    };

    public static bool OnProducts(BulkEditChange change) => All[change.Field].Products.Contains(change.Action);

    public static bool OnVariants(BulkEditChange change) => All[change.Field].Variants.Contains(change.Action);

    /// <summary>The permissions this edit needs, by what it really touches.</summary>
    public static IEnumerable<string> Permissions(BulkEditRequest request)
    {
        if (request.Scope != BulkEditScope.Variants && request.Changes.Any(OnProducts))
        {
            yield return CatalogPermissions.ProductsEdit;
        }

        if (request.Scope != BulkEditScope.Products && request.Changes.Any(OnVariants))
        {
            yield return CatalogPermissions.InventoryEdit;
        }

        if (request.Changes.Any(c => All[c.Field].Costs))
        {
            yield return CatalogPermissions.ViewCosts;
        }
    }

    /// <summary>What is wrong with the request itself, before any record is looked at.</summary>
    public static string? Problem(BulkEditRequest request)
    {
        if (request.Changes is not { Count: > 0 })
        {
            return "Choose at least one field to change.";
        }

        foreach (var change in request.Changes)
        {
            if (!All.TryGetValue(change.Field, out var field))
            {
                return $"'{change.Field}' can't be changed in bulk.";
            }

            if (!field.Products.Contains(change.Action) && !field.Variants.Contains(change.Action))
            {
                return $"'{change.Action}' doesn't work on '{change.Field}'.";
            }

            if (ValueProblem(change) is { } problem)
            {
                return $"{change.Field}: {problem}";
            }
        }

        // Two changes to one field would depend on their order. Filters and find-and-replace are told apart by their key.
        if (request.Changes.GroupBy(c => (c.Field, c.Field is Filter or Name ? c.Key?.Trim().ToLowerInvariant() : null)).Any(g => g.Count() > 1))
        {
            return "The same field is listed twice.";
        }

        if (request.Changes.Any(c => c.Field == Price) && request.Changes.Any(c => c.Field == Margin))
        {
            return "Change either the price or the margin, not both: the margin sets the price.";
        }

        // A variant's limits are its own or its product's as one set, so giving them up undoes any limit set next to it.
        var limits = request.Changes.Where(c => c.Field is MaxPerOrder or MaxPerDay or ManualReview or EliteExempt).Select(c => c.Action == BulkEditAction.Inherit).Distinct();
        if (limits.Count() > 1)
        {
            return "Purchase limits follow the product together: either set them, or make them all follow it.";
        }

        return request.Changes.Any(c => (request.Scope != BulkEditScope.Variants && OnProducts(c)) || (request.Scope != BulkEditScope.Products && OnVariants(c)))
            ? null
            : "None of these fields belongs to the kind of record you chose.";
    }

    private static string? ValueProblem(BulkEditChange change)
    {
        if ((change.Text?.Length ?? 0) > MaxText)
        {
            return "the text is too long.";
        }

        if (change.Action is BulkEditAction.IncreasePercent or BulkEditAction.DecreasePercent or BulkEditAction.PercentOff)
        {
            var most = change.Action switch { BulkEditAction.IncreasePercent => 1000m, BulkEditAction.DecreasePercent => 100m, _ => 95m };
            return change.Amount is > 0 && change.Amount <= most ? null : $"enter a percentage above 0 and up to {most:0}.";
        }

        if (change.Action is BulkEditAction.IncreaseAmount or BulkEditAction.DecreaseAmount)
        {
            return change.Amount is > 0 and <= ProductPublishGuard.MaxPrice ? null : "enter an amount above 0.";
        }

        if (change.Action == BulkEditAction.Inherit)
        {
            return change.Field == Filter && string.IsNullOrWhiteSpace(change.Key) ? "choose a filter." : null;
        }

        if (change.Field is AdditionalCategories or InternalCategories or Filter)
        {
            return change.Field == Filter && string.IsNullOrWhiteSpace(change.Key) ? "choose a filter."
                : change.Values is not { Count: > 0 } && change.Action != BulkEditAction.Replace ? "choose at least one value."
                : change.Field != Filter && (change.Values ?? []).Any(v => !Guid.TryParse(v, out _)) ? "one of the values is not valid."
                : null;
        }

        if (change.Field == Name)
        {
            return string.IsNullOrEmpty(change.Key) ? "enter the text to find." : null;
        }

        if (change.Action != BulkEditAction.Set)
        {
            return null;
        }

        return change.Field switch
        {
            Price or ElitePrice or SalePrice => change.Amount is > 0 and <= ProductPublishGuard.MaxPrice
                ? change.StartsOn is { } from && change.EndsOn is { } to && to <= from ? "the sale has to end after it starts." : null
                : "enter a price above 0.",
            ComparePrice or CostPrice => change.Amount is >= 0 and <= ProductPublishGuard.MaxPrice ? null : "enter a price of 0 or more.",
            Margin => change.Amount is >= 0 and < 100 ? null : "enter a margin from 0 to below 100.",
            LowStockThreshold or DeliveryCapacity => Whole(change.Amount) && change.Amount >= 0 ? null : "enter a whole number, 0 or more.",
            SortOrder => Whole(change.Amount) ? null : "enter a whole number.",
            MaxPerOrder or MaxPerDay => Whole(change.Amount) && change.Amount > 0 ? null : "enter a whole number above 0.",
            Fulfillment => Enum.TryParse<FulfillmentMode>(change.Text, out var mode) && Enum.IsDefined(mode) && !int.TryParse(change.Text, out _) ? null : "choose a delivery mode.",
            Category => change.Values is [var id] && Guid.TryParse(id, out _) ? null : "choose one category.",
            Badge => change.Values is { Count: > 0 and <= 2 } && change.Values.Any(v => !string.IsNullOrWhiteSpace(v))
                ? change.Values.Any(v => v?.Trim().Length > 60) ? "a badge can have up to 60 letters." : null
                : "enter the badge text.",
            ManualReview or EliteExempt => bool.TryParse(change.Text, out _) ? null : "choose yes or no.",
            AdditionalDescriptionEn or AdditionalDescriptionAr or VariantDescriptionAr => string.IsNullOrWhiteSpace(change.Text) ? "enter the text." : change.Text.Length > 4000 ? "up to 4000 letters." : null,
            _ => string.IsNullOrWhiteSpace(change.Text) ? "enter the text." : null,
        };
    }

    private static bool Whole(decimal? value) => value is { } v && v == decimal.Truncate(v) && Math.Abs(v) <= int.MaxValue;
}
