using System.Diagnostics;
using HAMBOX.Modules.Suppliers.Application.Abstractions;
using HAMBOX.Modules.Suppliers.Application.Contracts;
using HAMBOX.Modules.Suppliers.Domain.Suppliers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using static HAMBOX.Modules.Catalog.Application.Services.AdminLanguage;

namespace HAMBOX.Modules.Suppliers.Application.Services.PriceSearch;

public interface ISupplierPriceSearchService
{
    /// <summary>One search in the catalog of every supplier whose login is saved, cheapest first.</summary>
    Task<SupplierPriceSearchDto> SearchAsync(string? term, CancellationToken cancellationToken = default);

    /// <summary>The lowest price of each named product. Only the same product counts; near names come back for a person to look at.</summary>
    Task<IReadOnlyList<SupplierSheetMatchDto>> MatchAsync(IReadOnlyList<string> names, CancellationToken cancellationToken = default);
}

/// <summary>
/// Reads supplier catalogs live and never writes anything: no link is made and no price is stored.
/// </summary>
/// <remarks>
/// Gentle on purpose. A supplier that answers "too many requests" is cut off for every call, buying included, so each supplier gets
/// one question at a time with a pause between two, answers are kept for a few minutes, and one that failed is not asked again for a minute.
/// </remarks>
internal sealed class SupplierPriceSearchService(
    ISuppliersDbContext db,
    ISupplierProviderRegistry providerRegistry,
    ISupplierCurrencyRates currencyRates,
    IMemoryCache cache,
    ILogger<SupplierPriceSearchService> logger) : ISupplierPriceSearchService
{
    private const string ManualProviderType = "Manual";
    private const int PageSize = 100;
    private const int MaxNearOffers = 20;
    private const int MaxOthers = 5;
    private const int MaxOthersOfTheSame = 3;
    private static readonly Dictionary<Guid, long> Turns = [];
    private static readonly TimeSpan KeepAnswer = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LeaveAlone = TimeSpan.FromMinutes(1);

    /// <summary>Enough for a first full catalog download; settable for tests.</summary>
    internal TimeSpan PerSupplierTimeout { get; init; } = TimeSpan.FromSeconds(40);

    /// <summary>The least time between two questions to one supplier, whoever asks. Suppliers do not publish their limit for searches.</summary>
    internal TimeSpan Pace { get; init; } = TimeSpan.FromSeconds(1);

    private sealed record Source(Supplier Supplier, ISupplierProvider Provider);

    private sealed record Answer(Source Source, IReadOnlyList<SupplierCatalogItem> Items, bool Failed, bool MayHaveMore);

    public async Task<SupplierPriceSearchDto> SearchAsync(string? term, CancellationToken cancellationToken = default)
    {
        var rates = await currencyRates.GetAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(term))
        {
            return new SupplierPriceSearchDto(rates.BaseCurrency, [], []);
        }

        var (ready, notReady) = await LoadSourcesAsync(cancellationToken);
        var answers = await Task.WhenAll(ready.Select(s => AskAsync(s, term, items => items.Any(i => SupplierNameMatcher.ContainsAll(term, i)), cancellationToken)));

        var offers = new List<SupplierOfferDto>();
        var near = new List<SupplierOfferDto>();
        var statuses = notReady
            .Select(s => new SupplierSearchStatusDto(s.Id, s.Name, "NotReady", 0, false,
                Say("Its login details are not complete.", "بيانات الدخول الخاصة به غير مكتملة.")))
            .ToList();
        foreach (var answer in answers)
        {
            var hits = answer.Items.Where(i => SupplierNameMatcher.ContainsAll(term, i)).ToList();
            // Without a sure hit, what could still be it is listed after the sure ones. Another amount is another product, however cheap.
            var shown = hits.Count > 0
                ? hits
                : answer.Items.Where(i => SupplierNameMatcher.Compare(term, i) != SupplierMatch.None).Take(MaxNearOffers).ToList();
            (hits.Count > 0 ? offers : near).AddRange(shown.Select(i => ToOffer(answer.Source.Supplier, i, rates)));
            statuses.Add(new SupplierSearchStatusDto(
                answer.Source.Supplier.Id, answer.Source.Supplier.Name, answer.Failed ? "Failed" : "Ok", shown.Count, answer.MayHaveMore,
                answer.Failed ? Say("It did not answer. Try again in a minute.", "لم يرد. جرّب بعد دقيقة.") : null));
        }

        return new SupplierPriceSearchDto(rates.BaseCurrency, [.. Rank(offers), .. Rank(near)], statuses.OrderBy(s => s.SupplierName, StringComparer.OrdinalIgnoreCase).ToList());
    }

    public async Task<IReadOnlyList<SupplierSheetMatchDto>> MatchAsync(IReadOnlyList<string> names, CancellationToken cancellationToken = default)
    {
        var rates = await currencyRates.GetAsync(cancellationToken);
        var (ready, notReady) = await LoadSourcesAsync(cancellationToken);
        var rows = new List<SupplierSheetMatchDto>(names.Count);

        // One row at a time, so a supplier never has two questions from us at once.
        foreach (var name in names)
        {
            var answers = await Task.WhenAll(ready.Select(s => AskAsync(
                s, name, items => items.Any(i => SupplierNameMatcher.Compare(name, i) == SupplierMatch.Exact), cancellationToken)));

            var judged = answers
                .SelectMany(a => a.Items.Select(i => (Match: SupplierNameMatcher.Compare(name, i), Offer: ToOffer(a.Source.Supplier, i, rates))))
                .Where(x => x.Match != SupplierMatch.None)
                .ToList();
            var same = Rank(judged.Where(x => x.Match == SupplierMatch.Exact).Select(x => x.Offer));
            var near = Rank(judged.Where(x => x.Match == SupplierMatch.Review).Select(x => x.Offer));

            // Near names are shown beside a sure answer too: one of them may be the same card, only cheaper and written differently.
            var others = same.Skip(1).Take(MaxOthersOfTheSame).Concat(near).Concat(same.Skip(1 + MaxOthersOfTheSame)).Take(MaxOthers).ToList();

            rows.Add(new SupplierSheetMatchDto(
                name,
                same.Count > 0 ? "Found" : near.Count > 0 ? "Review" : "NotFound",
                same.FirstOrDefault(),
                others,
                ready.Count == 0 ? notReady.Select(s => s.Name).ToList() : answers.Where(a => a.Failed).Select(a => a.Source.Supplier.Name).ToList()));
        }

        return rows;
    }

    /// <summary>On sale first; then what we know we pay, before a listed price, before a face value; then the lowest.</summary>
    private static List<SupplierOfferDto> Rank(IEnumerable<SupplierOfferDto> offers) => offers
        .OrderByDescending(o => o.Available)
        .ThenByDescending(o => Enum.Parse<SupplierPriceBasis>(o.PriceBasis))
        .ThenBy(o => o.PriceInBase ?? decimal.MaxValue)
        .ThenBy(o => o.SupplierName, StringComparer.OrdinalIgnoreCase)
        .ThenBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
        .ToList();

    private static SupplierOfferDto ToOffer(Supplier supplier, SupplierCatalogItem item, CurrencyConversion rates)
    {
        var isCost = item is { PriceBasis: SupplierPriceBasis.Cost, UnitCost: not null };
        var price = isCost ? item.UnitCost : item.MinFaceValue;
        var currency = (isCost ? item.CostCurrency : null) ?? item.Currency;
        var inBase = item.PriceBasis == SupplierPriceBasis.FaceValue || price is null ? null : rates.NormalizeToBaseCurrency(price.Value, currency);
        return new SupplierOfferDto(
            supplier.Id, supplier.Name, item.ExternalProductId, item.Name, item.BrandName, item.PriceBasis.ToString(),
            price, !isCost && item.MaxFaceValue != item.MinFaceValue ? item.MaxFaceValue : null, currency,
            inBase is null ? null : Math.Round(inBase.Value, 4), item.Available, item.ImageUrl, supplier.IsEnabled);
    }

    /// <summary>A supplier that is off is asked too, so its prices can be compared before it is turned on. Reading a catalog sells and buys nothing.</summary>
    private async Task<(List<Source> Ready, List<Supplier> NotReady)> LoadSourcesAsync(CancellationToken cancellationToken)
    {
        var suppliers = await db.Suppliers.AsNoTracking()
            .Where(s => s.ProviderType != ManualProviderType).ToListAsync(cancellationToken);
        var ready = new List<Source>();
        var notReady = new List<Supplier>();
        foreach (var supplier in suppliers)
        {
            if (supplier.HasCredentialsConfigured && providerRegistry.Resolve(supplier.ProviderType) is { IsSuccess: true } provider)
            {
                ready.Add(new Source(supplier, provider.Value));
            }
            else
            {
                notReady.Add(supplier);
            }
        }

        return (ready, notReady);
    }

    /// <summary>Asks with one wording after another until <paramref name="enough"/>, and returns everything that came back.</summary>
    private async Task<Answer> AskAsync(
        Source source, string asked, Func<IReadOnlyList<SupplierCatalogItem>, bool> enough, CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, SupplierCatalogItem>(StringComparer.Ordinal);
        var mayHaveMore = false;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(PerSupplierTimeout);

        foreach (var term in SupplierNameMatcher.SearchTerms(asked))
        {
            var items = await AskOnceAsync(source, term, limit.Token, cancellationToken);
            if (items is null)
            {
                return new Answer(source, [.. found.Values], Failed: true, mayHaveMore);
            }

            mayHaveMore |= items.Count >= PageSize;
            foreach (var item in items)
            {
                found.TryAdd(item.ExternalProductId, item);
            }

            if (enough(items))
            {
                break;
            }
        }

        return new Answer(source, [.. found.Values], Failed: false, mayHaveMore);
    }

    /// <summary>Shared by every search on the site: two people with two sheets still make one slow line at the supplier.</summary>
    private async Task WaitForTurnAsync(Guid supplierId, CancellationToken cancellationToken)
    {
        TimeSpan wait;
        lock (Turns)
        {
            var now = Stopwatch.GetTimestamp();
            var turn = Math.Max(now, Turns.GetValueOrDefault(supplierId));
            Turns[supplierId] = turn + (long)(Pace.TotalSeconds * Stopwatch.Frequency);
            wait = Stopwatch.GetElapsedTime(now, turn);
        }

        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, cancellationToken);
        }
    }

    /// <summary>Null when the supplier did not answer.</summary>
    private async Task<IReadOnlyList<SupplierCatalogItem>?> AskOnceAsync(Source source, string term, CancellationToken limited, CancellationToken caller)
    {
        var supplier = source.Supplier;
        var restKey = $"supplier-price-search:rest:{supplier.Id:N}";
        var answerKey = $"supplier-price-search:{supplier.Id:N}:{term.ToLowerInvariant()}";
        if (cache.TryGetValue(answerKey, out IReadOnlyList<SupplierCatalogItem>? kept))
        {
            return kept;
        }

        if (cache.TryGetValue(restKey, out _))
        {
            return null;
        }

        await WaitForTurnAsync(supplier.Id, caller);
        if (cache.TryGetValue(restKey, out _))
        {
            return null;
        }

        try
        {
            var context = new SupplierProviderContext(
                supplier.Id, supplier.Code, supplier.BaseUrl,
                new SupplierProviderCredentials(supplier.ApiKey, supplier.ApiSecret, supplier.Username, supplier.Password, supplier.BearerToken, supplier.OAuthSettingsJson),
                supplier.SettingsJson);
            var result = await source.Provider.SearchCatalogAsync(new SupplierCatalogQuery(term, 1, PageSize), context, limited);
            if (result.IsSuccess)
            {
                return cache.Set(answerKey, result.Items, KeepAnswer);
            }

            logger.LogWarning("Supplier price search: {SupplierCode} did not answer: {Message}", supplier.Code, result.Message);
        }
        catch (Exception ex) when (!caller.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Supplier price search failed for supplier {SupplierCode}.", supplier.Code);
        }

        cache.Set(restKey, true, LeaveAlone);
        return null;
    }
}
