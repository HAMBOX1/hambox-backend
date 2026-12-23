using System.Linq.Expressions;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Application.Features.Products.Storefront;

/// <summary>What a customer asks of the thing they would buy. <paramref name="Attributes"/>: filter key to its accepted values.</summary>
/// <param name="CategoryScope">The categories in view: a variant filed elsewhere under a category of its own does not answer for its product.</param>
/// <param name="VariantIds">When set, only these variants count (the ones that can be bought right now).</param>
internal sealed record OfferFilter(
    IReadOnlyDictionary<string, IReadOnlyList<string>>? Attributes = null,
    decimal? MinPrice = null,
    decimal? MaxPrice = null,
    IReadOnlyCollection<Guid>? CategoryScope = null,
    IReadOnlyCollection<Guid>? VariantIds = null,
    bool OnSaleOnly = false);

/// <summary>
/// The one place that decides whether a product answers the filters. Everything asked must be true of one and the same variant on
/// sale; a product with no variant on sale answers with its own values. The product list, the counts and the price range all use it.
/// </summary>
/// <remarks>
/// Who answers each choice is looked up first, one small query per choice, and combined here. Asked all at once, SQL Server takes
/// seconds on a full catalog.
/// </remarks>
internal sealed class ProductOffers
{
    internal sealed record Answer
    {
        public Guid ProductId { get; init; }
        public string Key { get; init; } = string.Empty;
        public string Value { get; init; } = string.Empty;
    }

    private sealed record VariantAnswer
    {
        public Guid VariantId { get; init; }
        public string Key { get; init; } = string.Empty;
        public string Value { get; init; } = string.Empty;
    }

    /// <summary>Who answers one choice: variants on sale, and products that have none.</summary>
    private sealed record Answering(HashSet<Guid> Variants, HashSet<Guid> Products);

    private const string Price = "\0price";

    private readonly ICatalogDbContext db;
    private readonly Dictionary<string, Answering> choices;

    private ProductOffers(ICatalogDbContext db, OfferFilter filter, Dictionary<string, Answering> choices) =>
        (this.db, Filter, this.choices) = (db, filter, choices);

    public OfferFilter Filter { get; private init; }

    /// <summary>True when nothing was asked: every product in view is fine.</summary>
    public bool IsOpen => choices.Count == 0 && Filter is { VariantIds: null, OnSaleOnly: false };

    public static IQueryable<ProductVariant> OnSale(ICatalogDbContext db) =>
        db.ProductVariants.AsNoTracking().Where(v => v.Status == ProductVariantStatus.Active && v.IsVisible && !v.IsDeleted);

    internal sealed record VariantPrice
    {
        public Guid VariantId { get; init; }
        public Guid ProductId { get; init; }
        public decimal Price { get; init; }
    }

    /// <summary>What each variant sells for now: a sale that is running, else its own price, else its product's.</summary>
    /// <remarks>The product is joined, not taken from an outer query: SQL Server refuses an aggregate that mixes the two.</remarks>
    public static IQueryable<VariantPrice> Prices(ICatalogDbContext db, IQueryable<ProductVariant> variants)
    {
        var now = DateTimeOffset.UtcNow;
        return variants.Join(db.Products.AsNoTracking(), v => v.ProductId, p => p.Id, (v, p) => new VariantPrice
        {
            VariantId = v.Id,
            ProductId = p.Id,
            Price = v.SalePrice != null && (v.SaleStartsOn == null || v.SaleStartsOn <= now) && (v.SaleEndsOn == null || now <= v.SaleEndsOn)
                ? v.SalePrice.Value
                : v.PriceOverride ?? p.Price,
        });
    }

    /// <summary>Sorted by the price a product starts from: its cheapest variant on sale, or its own price when it has none.</summary>
    public static IOrderedQueryable<Product> ByPrice(ICatalogDbContext db, IQueryable<Product> products, bool descending)
    {
        var prices = Prices(db, OnSale(db));
        return descending
            ? products.OrderByDescending(p => prices.Where(x => x.ProductId == p.Id).Min(x => (decimal?)x.Price) ?? p.Price)
            : products.OrderBy(p => prices.Where(x => x.ProductId == p.Id).Min(x => (decimal?)x.Price) ?? p.Price);
    }

    public static async Task<ProductOffers> ResolveAsync(ICatalogDbContext db, OfferFilter filter, CancellationToken cancellationToken)
    {
        var choices = new Dictionary<string, Answering>();
        var onSale = OnSale(db);
        foreach (var group in (filter.Attributes ?? new Dictionary<string, IReadOnlyList<string>>()).GroupBy(a => a.Key.Trim().ToLowerInvariant()))
        {
            var key = group.Key;
            var values = group.SelectMany(a => a.Value).Select(v => v.Trim().ToLowerInvariant()).Where(v => v.Length > 0).Distinct().ToList();
            if (values.Count == 0)
            {
                continue;
            }

            // Its own answer (a filter value or an option), else what its product says.
            var options = OptionAnswers(db).Where(a => a.Key == key);
            var tagged = await ProductTags(db).Where(a => a.Key == key && values.Contains(a.Value)).Select(a => a.ProductId).Distinct().ToListAsync(cancellationToken);
            var variants = (await options.Where(a => values.Contains(a.Value)).Select(a => a.VariantId)
                .Union(OwnAnswers(db).Where(a => a.Key == key && values.Contains(a.Value)).Select(a => a.VariantId))
                .ToListAsync(cancellationToken)).ToHashSet();
            if (tagged.Count > 0)
            {
                var answered = db.VariantFilters.AsNoTracking().Where(f => db.FilterDefinitions.Any(d => d.Id == f.FilterId && d.Key == key && d.IsActive));
                variants.UnionWith(await onSale.Where(v => tagged.Contains(v.ProductId)
                        && !answered.Any(f => f.VariantId == v.Id) && !options.Any(a => a.VariantId == v.Id))
                    .Select(v => v.Id)
                    .ToListAsync(cancellationToken));
            }

            choices[key] = new Answering(variants, tagged.ToHashSet());
        }

        if (filter.MinPrice is not null || filter.MaxPrice is not null)
        {
            var (min, max) = (filter.MinPrice ?? 0m, filter.MaxPrice);
            choices[Price] = new Answering(
                (await Prices(db, onSale).Where(x => x.Price >= min && (max == null || x.Price <= max)).Select(x => x.VariantId).ToListAsync(cancellationToken)).ToHashSet(),
                (await db.Products.AsNoTracking().Where(p => p.Price >= min && (max == null || p.Price <= max)).Select(p => p.Id)
                    .ToListAsync(cancellationToken)).ToHashSet());
        }

        return new ProductOffers(db, filter, choices);
    }

    /// <summary>The same choices wherever the product is filed.</summary>
    public ProductOffers InEveryCategory() => new(db, Filter with { CategoryScope = null }, choices);

    /// <summary>The same choices whatever it costs.</summary>
    public ProductOffers AtAnyPrice() =>
        new(db, Filter with { MinPrice = null, MaxPrice = null }, choices.Where(c => c.Key != Price).ToDictionary(c => c.Key, c => c.Value));

    /// <summary>Narrows <paramref name="query"/> to the products with something that answers every choice at once.</summary>
    public IQueryable<Product> Apply(IQueryable<Product> query)
    {
        if (IsOpen)
        {
            return query;
        }

        var variants = Variants();
        if (!PlainProductsCount)
        {
            return query.Where(p => variants.Any(v => v.ProductId == p.Id));
        }

        var plain = WithoutVariants(query);
        return query.Where(p => variants.Any(v => v.ProductId == p.Id) || plain.Any(x => x.Id == p.Id));
    }

    /// <summary>The variants on sale that answer every choice at once, leaving out the filter <paramref name="exceptKey"/>.</summary>
    public IQueryable<ProductVariant> Variants(string? exceptKey = null)
    {
        var variants = OnSale(db);
        if (Filter.CategoryScope is { Count: > 0 } scope)
        {
            var filed = db.Products.AsNoTracking().Where(p => scope.Contains(p.CategoryId)).Select(p => p.Id)
                .Union(db.ProductCategories.AsNoTracking().Where(c => scope.Contains(c.CategoryId)).Select(c => c.ProductId));
            var inside = OnSale(db).Where(v => filed.Contains(v.ProductId)).Select(v => v.Id)
                .Union(db.ProductVariants.AsNoTracking().Where(v => v.CategoryId != null && scope.Contains(v.CategoryId.Value)).Select(v => v.Id))
                .Union(db.VariantCategories.AsNoTracking().Where(c => scope.Contains(c.CategoryId)).Select(c => c.VariantId));
            variants = variants.Where(v => inside.Contains(v.Id));
        }

        if (Filter.OnSaleOnly)
        {
            var now = DateTimeOffset.UtcNow;
            variants = variants.Where(v => v.SalePrice != null && (v.SaleStartsOn == null || v.SaleStartsOn <= now) && (v.SaleEndsOn == null || now <= v.SaleEndsOn));
        }

        return Everyone(exceptKey, c => c.Variants, Filter.VariantIds) is { } allowed ? variants.Where(v => allowed.Contains(v.Id)) : variants;
    }

    /// <summary>The products of <paramref name="products"/> with nothing on sale, judged by their own values and price.</summary>
    public IQueryable<Product> WithoutVariants(IQueryable<Product> products, string? exceptKey = null)
    {
        var onSale = OnSale(db);
        var plain = products.Where(p => !onSale.Any(v => v.ProductId == p.Id));
        return Everyone(exceptKey, c => c.Products, null) is { } allowed ? plain.Where(p => allowed.Contains(p.Id)) : plain;
    }

    /// <summary>A product with nothing on sale is never in stock nor on offer.</summary>
    public bool PlainProductsCount => Filter is { VariantIds: null, OnSaleOnly: false };

    /// <summary>
    /// How many of <paramref name="products"/> offer each value of each filter, counting only what answers the choices
    /// (without <paramref name="exceptKey"/>, whose other values stay alternatives). Keys and values are lower case.
    /// </summary>
    public async Task<Dictionary<(string Key, string Value), int>> CountAsync(IQueryable<Product> products, string? exceptKey, CancellationToken cancellationToken)
    {
        var rows = await Answers(products, exceptKey)
            .GroupBy(a => new { a.Key, a.Value })
            .Select(g => new { g.Key.Key, g.Key.Value, Count = g.Count() })
            .ToListAsync(cancellationToken);
        return rows.GroupBy(r => (r.Key.ToLowerInvariant(), r.Value.ToLowerInvariant())).ToDictionary(g => g.Key, g => g.Sum(r => r.Count));
    }

    /// <summary>Every value that each of <paramref name="products"/> offers, once each.</summary>
    public IQueryable<Answer> Answers(IQueryable<Product> products, string? exceptKey = null)
    {
        var variants = Variants(exceptKey).Where(v => products.Any(p => p.Id == v.ProductId));
        var options = OptionAnswers(db);
        Expression<Func<ProductVariant, VariantAnswer, Answer>> toAnswer = (v, a) => new Answer { ProductId = v.ProductId, Key = a.Key, Value = a.Value };

        var answers = variants.Join(options, v => v.Id, a => a.VariantId, toAnswer)
            .Union(variants.Join(OwnAnswers(db), v => v.Id, a => a.VariantId, toAnswer))
            .Union(
                from v in variants
                join tag in db.ProductFilterValues.AsNoTracking() on v.ProductId equals tag.ProductId
                join definition in db.FilterDefinitions.AsNoTracking() on tag.FilterId equals definition.Id
                join value in db.FilterValues.AsNoTracking() on tag.FilterValueId equals value.Id
                where definition.IsActive
                    && !db.VariantFilters.Any(f => f.VariantId == v.Id && f.FilterId == tag.FilterId)
                    && !options.Any(o => o.VariantId == v.Id && o.Key == definition.Key)
                select new Answer { ProductId = v.ProductId, Key = definition.Key, Value = value.Value });
        if (PlainProductsCount)
        {
            answers = answers.Union(WithoutVariants(products, exceptKey).Join(ProductTags(db), p => p.Id, a => a.ProductId, (_, a) => a));
        }

        return answers;
    }

    /// <summary>Those that answer every choice but <paramref name="exceptKey"/>; null when that leaves nothing to answer.</summary>
    private List<Guid>? Everyone(string? exceptKey, Func<Answering, HashSet<Guid>> side, IReadOnlyCollection<Guid>? also)
    {
        var sets = choices.Where(c => c.Key != exceptKey).Select(c => side(c.Value)).ToList();
        if (sets.Count == 0)
        {
            return also?.ToList();
        }

        var all = sets.OrderBy(s => s.Count).First().ToHashSet();
        sets.ForEach(all.IntersectWith);
        if (also is not null)
        {
            all.IntersectWith(also);
        }

        return all.ToList();
    }

    private static IQueryable<VariantAnswer> OptionAnswers(ICatalogDbContext db) =>
        from chosen in db.ProductVariantOptions.AsNoTracking()
        join option in db.ProductOptions.AsNoTracking() on chosen.OptionId equals option.Id
        join optionGroup in db.ProductOptionGroups.AsNoTracking() on option.OptionGroupId equals optionGroup.Id
        select new VariantAnswer { VariantId = chosen.VariantId, Key = optionGroup.Key, Value = option.Value };

    private static IQueryable<VariantAnswer> OwnAnswers(ICatalogDbContext db) =>
        from own in db.VariantFilterValues.AsNoTracking()
        join definition in db.FilterDefinitions.AsNoTracking() on own.FilterId equals definition.Id
        join value in db.FilterValues.AsNoTracking() on own.FilterValueId equals value.Id
        where definition.IsActive
        select new VariantAnswer { VariantId = own.VariantId, Key = definition.Key, Value = value.Value };

    private static IQueryable<Answer> ProductTags(ICatalogDbContext db) =>
        from tag in db.ProductFilterValues.AsNoTracking()
        join definition in db.FilterDefinitions.AsNoTracking() on tag.FilterId equals definition.Id
        join value in db.FilterValues.AsNoTracking() on tag.FilterValueId equals value.Id
        where definition.IsActive
        select new Answer { ProductId = tag.ProductId, Key = definition.Key, Value = value.Value };
}
