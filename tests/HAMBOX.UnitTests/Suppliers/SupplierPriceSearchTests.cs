using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Infrastructure.Packaging;
using HAMBOX.Modules.Suppliers.Application.Abstractions;
using HAMBOX.Modules.Suppliers.Application.Contracts;
using HAMBOX.Modules.Suppliers.Application.Services.PriceSearch;
using HAMBOX.Modules.Suppliers.Domain.Suppliers;
using HAMBOX.Modules.Suppliers.Infrastructure.Persistence;
using HAMBOX.Modules.Suppliers.Infrastructure.Services;
using HAMBOX.Modules.Suppliers.Application.Services;
using HAMBOX.UnitTests.Commerce.TestDoubles;
using HAMBOX.UnitTests.Suppliers.TestDoubles;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace HAMBOX.UnitTests.Suppliers;

/// <summary>One search across every supplier, and the same search for a sheet of product names. Reads only: nothing here may ever link a product.</summary>
public sealed class SupplierPriceSearchTests
{
    private static SupplierCatalogItem Item(string name, decimal? cost = null, bool available = true, string currency = "USD", string? brand = null, string? id = null) => new(
        id ?? name, name, brand, currency, cost, cost, available,
        PriceBasis: cost is null ? SupplierPriceBasis.FaceValue : SupplierPriceBasis.Cost, UnitCost: cost, CostCurrency: cost is null ? null : currency);

    private static SupplierCatalogItem Priced(SupplierPriceBasis basis, string name, decimal min, decimal max) =>
        new(name, name, null, "USD", min, max, true, PriceBasis: basis);

    [Theory]
    [InlineData("Steam 10 USD", "Steam Gift Card 10 USD", SupplierMatch.Exact)]
    [InlineData("Steam $10", "Steam Wallet Code 10.00 USD GLOBAL", SupplierMatch.Exact)]
    [InlineData("steam gift card 10$ us", "Steam Card USA 10 USD", SupplierMatch.Exact)]
    [InlineData("PS5 God of War", "God of War (PS5) Key", SupplierMatch.Exact)]
    [InlineData("Steam ١٠ USD", "Steam 10 USD", SupplierMatch.Exact)]
    [InlineData("Google Play 1,000 INR India", "Google Play 1000 INR India", SupplierMatch.Exact)]
    // The amount, currency or country differs: a different product, however alike the words are.
    [InlineData("PSN 50 USD", "PSN 10 USD", SupplierMatch.None)]
    [InlineData("Steam 10 USD", "Steam 100 USD", SupplierMatch.None)]
    [InlineData("Steam 10 USD", "Steam 10 EUR", SupplierMatch.None)]
    [InlineData("Amazon 25 US", "Amazon 25 UK", SupplierMatch.None)]
    [InlineData("Netflix 25 USD", "Spotify 25 USD", SupplierMatch.None)]
    // One side says less than the other: a person has to look.
    [InlineData("Steam 10", "Steam 10 TRY Turkey", SupplierMatch.Review)]
    [InlineData("Steam", "Steam 10 USD", SupplierMatch.Review)]
    [InlineData("Xbox Game Pass 1 Month", "Xbox Game Pass Ultimate 1 Month", SupplierMatch.Review)]
    [InlineData("Amazon 25 USD US", "Amazon 25 USD", SupplierMatch.Review)]
    public void Matching(string asked, string offered, SupplierMatch expected) =>
        Assert.Equal(expected, SupplierNameMatcher.Compare(asked, Item(offered, 9m)));

    [Fact]
    public void A_card_sold_in_a_range_that_covers_the_amount_is_only_ever_a_maybe()
    {
        Assert.Equal(SupplierMatch.Review, SupplierNameMatcher.Compare("Amazon 25 USD", Priced(SupplierPriceBasis.FaceValue, "Amazon USD", 1m, 500m)));
        Assert.Equal(SupplierMatch.None, SupplierNameMatcher.Compare("Amazon 900 USD", Priced(SupplierPriceBasis.FaceValue, "Amazon USD", 1m, 500m)));
    }

    [Fact]
    public void The_brand_counts_as_part_of_the_name() =>
        Assert.Equal(SupplierMatch.Exact, SupplierNameMatcher.Compare("Cyberpunk 2077 Steam", Item("Cyberpunk 2077", 20m, brand: "Steam")));

    private sealed record Shop(string Name, FakeSupplierProvider Provider);

    private static Shop Sells(string name, params SupplierCatalogItem[] items)
    {
        var provider = new FakeSupplierProvider(name)
        {
            // Like the real ones: the words must appear in the name as typed.
            CatalogResponder = (q, _) => Task.FromResult(new SupplierCatalogSearchResult(
                true, items.Where(i => i.Name.Contains(q.SearchTerm ?? "", StringComparison.OrdinalIgnoreCase)).ToList(), null)),
        };
        return new Shop(name, provider);
    }

    private static async Task<(SupplierPriceSearchService Search, SuppliersDbContext Db)> CreateAsync(params Shop[] shops) => await CreateAsync(TimeSpan.Zero, shops);

    private static async Task<(SupplierPriceSearchService Search, SuppliersDbContext Db)> CreateAsync(TimeSpan pace, params Shop[] shops)
    {
        var db = SuppliersTestDbContextFactory.Create();
        foreach (var shop in shops)
        {
            db.Suppliers.Add(Supplier.Create(shop.Name, shop.Name, shop.Name, SupplierAuthenticationType.None, null, 0));
        }

        await db.SaveChangesAsync();
        var search = new SupplierPriceSearchService(
            db, new SupplierProviderRegistry([.. shops.Select(s => s.Provider), new ManualSupplierProvider()]),
            new SupplierCurrencyRates(new FakeCommerceSettingsProvider(), new FakeCurrencyExchangeRateProvider()),
            new MemoryCache(new MemoryCacheOptions()), NullLogger<SupplierPriceSearchService>.Instance)
        { PerSupplierTimeout = TimeSpan.FromMilliseconds(400), Pace = pace };
        return (search, db);
    }

    [Fact]
    public async Task All_suppliers_come_back_in_one_list_cheapest_first_across_currencies()
    {
        var (search, _) = await CreateAsync(
            Sells("A", Item("Steam 10 USD", 9.8m), Item("Steam 10 USD promo", 5m, available: false)),
            Sells("B", Item("Steam 10 USD Global", 8.74m, currency: "EUR")), // 9.50 USD
            Sells("C", Priced(SupplierPriceBasis.Listed, "Steam 10 USD key", 1m, 1m), Priced(SupplierPriceBasis.FaceValue, "Steam 10 USD card", 1m, 500m)));

        var result = await search.SearchAsync("steam 10");

        Assert.Equal(["B", "A", "C", "C", "A"], result.Items.Select(i => i.SupplierName));
        Assert.Equal(9.5m, result.Items[0].PriceInBase);
        Assert.Equal(("Cost", 8.74m, "EUR"), (result.Items[0].PriceBasis, result.Items[0].Price, result.Items[0].Currency));
        Assert.Equal(["Listed", "FaceValue"], result.Items.Skip(2).Take(2).Select(i => i.PriceBasis));
        Assert.Equal((1m, 500m), (result.Items[3].Price, result.Items[3].MaxPrice));
        Assert.Null(result.Items[3].PriceInBase);
        Assert.False(result.Items[4].Available);
        Assert.Equal("USD", result.BaseCurrency);
        Assert.All(result.Suppliers, s => Assert.Equal("Ok", s.Status));
    }

    [Fact]
    public async Task Another_amount_is_never_offered_as_a_cheaper_one_and_a_near_name_comes_last()
    {
        var (search, _) = await CreateAsync(
            Sells("A", Item("Steam 20 USD", 18.7m)), Sells("B", Item("Steam 10 USD", 9m)), Sells("C", Item("Steam 20", 5m)));

        var result = await search.SearchAsync("steam 20 usd");

        Assert.Equal(["Steam 20 USD", "Steam 20"], result.Items.Select(i => i.Name));
    }

    [Fact]
    public async Task One_broken_or_slow_supplier_is_named_and_the_rest_still_answer()
    {
        var broken = Sells("Broken");
        broken.Provider.CatalogResponder = (_, _) => throw new InvalidOperationException("secret detail");
        var slow = Sells("Slow");
        slow.Provider.CatalogResponder = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null!; };
        var (search, _) = await CreateAsync(broken, slow, Sells("Good", Item("Steam 10 USD", 9m)));

        var result = await search.SearchAsync("steam 10 usd");

        Assert.Equal("Good", Assert.Single(result.Items).SupplierName);
        var status = result.Suppliers.ToDictionary(s => s.SupplierName);
        Assert.Equal(("Failed", "Failed", "Ok"), (status["Broken"].Status, status["Slow"].Status, status["Good"].Status));
        Assert.DoesNotContain("secret", status["Broken"].Message ?? "");
    }

    [Fact]
    public async Task A_supplier_that_failed_is_left_alone_for_a_while_so_buying_from_it_is_not_blocked()
    {
        var broken = Sells("Broken");
        broken.Provider.CatalogResponder = (_, _) => Task.FromResult(new SupplierCatalogSearchResult(false, [], "Too many requests"));
        var (search, _) = await CreateAsync(broken);

        await search.MatchAsync(["Steam 10 USD", "Netflix 25 USD", "Xbox 5 USD"]);

        Assert.Single(broken.Provider.CatalogTerms);
    }

    [Fact]
    public async Task A_long_sheet_leaves_time_between_two_questions_to_one_supplier()
    {
        var asked = new List<long>();
        var shop = Sells("A", Item("Steam 10 USD", 9m), Item("Netflix 25 USD", 24m), Item("Xbox 5 USD", 5m));
        var answer = shop.Provider.CatalogResponder;
        shop.Provider.CatalogResponder = (q, c) =>
        {
            asked.Add(System.Diagnostics.Stopwatch.GetTimestamp());
            return answer!(q, c);
        };
        var (search, _) = await CreateAsync(TimeSpan.FromMilliseconds(120), shop);

        var rows = await search.MatchAsync(["Steam 10 USD", "Netflix 25 USD", "Xbox 5 USD"]);

        Assert.All(rows, r => Assert.Equal("Found", r.Status));
        Assert.Equal(3, asked.Count);
        // Measured over the whole line: one late timer must not fail it.
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(asked[0], asked[2]) >= TimeSpan.FromMilliseconds(200));
    }

    [Fact]
    public async Task Rows_about_the_same_brand_share_one_question_to_the_supplier()
    {
        var shop = Sells("A", Item("Steam 10 USD", 9m), Item("Steam 20 USD", 18m), Item("Steam 50 USD", 45m));
        var (search, _) = await CreateAsync(shop);

        var rows = await search.MatchAsync(["Steam 10 USD", "Steam 20 USD", "Steam 50 USD"]);

        Assert.Equal([9m, 18m, 45m], rows.Select(r => r.Best!.Price));
        Assert.Equal("steam", Assert.Single(shop.Provider.CatalogTerms));
    }

    [Fact]
    public async Task A_supplier_that_is_off_is_searched_too_and_says_so()
    {
        var (search, db) = await CreateAsync(Sells("Off", Item("Steam 10 USD", 1m)), Sells("On", Item("Steam 10 USD", 9m)));
        db.Suppliers.Single(s => s.Name == "Off").Disable();
        await db.SaveChangesAsync();

        var result = await search.SearchAsync("steam 10 usd");
        var row = Assert.Single(await search.MatchAsync(["Steam 10 USD"]));

        Assert.Equal([("Off", false), ("On", true)], result.Items.Select(i => (i.SupplierName, i.SupplierEnabled)));
        Assert.Equal(("Off", false), (row.Best!.SupplierName, row.Best.SupplierEnabled));
        Assert.True(Assert.Single(row.Others).SupplierEnabled);
        Assert.False(db.Suppliers.Single(s => s.Name == "Off").IsEnabled);

        var sheet = SupplierPriceSheet.Result([row]);
        Assert.Contains("A (off)", SupplierPriceSheet.Result([row with { Best = row.Best with { SupplierName = "A" } }]).Rows[0]);
        Assert.Contains(sheet.Rows[0], c => c.StartsWith("On: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task When_nobody_can_be_asked_a_row_names_them_instead_of_only_saying_not_found()
    {
        var (search, db) = await CreateAsync();
        db.Suppliers.Add(Supplier.Create("NoKeys", "NOKEYS", "Bamboo", SupplierAuthenticationType.ApiKey, null, 0));
        await db.SaveChangesAsync();

        Assert.Equal(["NoKeys"], Assert.Single(await search.MatchAsync(["Steam 10 USD"])).NotAnswered);
    }

    [Fact]
    public async Task Manual_and_unready_suppliers_are_not_asked()
    {
        var (search, db) = await CreateAsync(Sells("On", Item("Steam 10 USD", 9m)));
        db.Suppliers.Add(Supplier.Create("Hand", "HAND", "Manual", SupplierAuthenticationType.None, null, 0));
        db.Suppliers.Add(Supplier.Create("NoKeys", "NOKEYS", "On", SupplierAuthenticationType.ApiKey, null, 0));
        await db.SaveChangesAsync();

        var result = await search.SearchAsync("steam 10 usd");

        Assert.Equal("On", Assert.Single(result.Items).SupplierName);
        Assert.Equal([("NoKeys", "NotReady"), ("On", "Ok")], result.Suppliers.Select(s => (s.SupplierName, s.Status)).Order());
    }

    [Fact]
    public async Task The_sheet_takes_the_lowest_real_price_of_the_same_product_only()
    {
        var (search, db) = await CreateAsync(
            Sells("A", Item("PSN 50 USD", 47m), Item("PSN 10 USD", 9m)),
            Sells("B", Item("PSN 50 USD Global", 46m), Item("PSN 50 USD card", 30m, available: false)),
            Sells("C", Priced(SupplierPriceBasis.Listed, "PSN 50 USD key", 1m, 1m)));

        var row = Assert.Single(await search.MatchAsync(["PSN 50 USD"]));

        Assert.Equal(("Found", "B", 46m, true), (row.Status, row.Best!.SupplierName, row.Best.Price, row.Best.Available));
        Assert.Equal(["A", "C", "B"], row.Others.Select(o => o.SupplierName));
        Assert.DoesNotContain(row.Others, o => o.Name == "PSN 10 USD");
        Assert.Empty(db.SupplierProductMappings);
    }

    [Fact]
    public async Task A_near_name_is_offered_for_review_and_never_taken_as_the_answer()
    {
        var (search, _) = await CreateAsync(Sells("A", Item("Steam 10 TRY Turkey", 0.3m, currency: "USD")));

        var rows = await search.MatchAsync(["Steam 10", "Netflix 25 USD"]);

        Assert.Equal(("Review", (SupplierOfferDto?)null), (rows[0].Status, rows[0].Best));
        Assert.Single(rows[0].Others);
        Assert.Equal(("NotFound", 0), (rows[1].Status, rows[1].Others.Count));
    }

    [Fact]
    public async Task A_near_name_is_shown_next_to_a_sure_answer_however_many_sure_ones_there_are()
    {
        var (search, _) = await CreateAsync(
            Sells("A", [.. Enumerable.Range(0, 8).Select(i => Item("Steam 10 USD" + new string(' ', i), 9.5m + i))]),
            Sells("B", Item("Steam 10 USD USA", 8.9m)));

        var row = Assert.Single(await search.MatchAsync(["Steam 10 USD"]));

        Assert.Equal(("Found", "A", 9.5m), (row.Status, row.Best!.SupplierName, row.Best.Price));
        Assert.Equal(5, row.Others.Count);
        Assert.Contains(row.Others, o => o.SupplierName == "B");
    }

    [Fact]
    public async Task A_row_says_which_suppliers_did_not_answer()
    {
        var broken = Sells("Broken");
        broken.Provider.CatalogResponder = (_, _) => throw new InvalidOperationException();
        var (search, _) = await CreateAsync(broken, Sells("A", Item("Steam 10 USD", 9m)));

        var rows = await search.MatchAsync(["Steam 10 USD", "Steam 20 USD"]);

        Assert.All(rows, r => Assert.Equal(["Broken"], r.NotAnswered));
    }

    [Fact]
    public async Task An_empty_search_asks_nobody()
    {
        var shop = Sells("A", Item("Steam 10 USD", 9m));
        var (search, _) = await CreateAsync(shop);
        Assert.Empty((await search.SearchAsync("  ")).Items);
        Assert.Empty(shop.Provider.CatalogTerms);
    }

    // ─── The sheet itself ───────────────────────────────────────

    [Theory]
    [InlineData("Product Name")]
    [InlineData("name")]
    [InlineData("اسم المنتج")]
    public void The_name_column_is_found_by_its_title(string title)
    {
        var parsed = SupplierPriceSheet.ReadNames(new FilterSheet(["Qty", title], [["3", " Steam 10 USD "], ["1", ""], ["2", "steam 10 usd"], ["2", "Xbox 5"]]));
        Assert.Equal([(2, "Steam 10 USD"), (5, "Xbox 5")], parsed.Rows.Select(r => (r.Row, r.Name)));
        Assert.Equal((1, 1), (parsed.Repeated, parsed.Empty));
    }

    [Fact]
    public void A_plain_list_with_no_title_keeps_its_first_line()
    {
        var parsed = SupplierPriceSheet.ReadNames(new FilterSheet(["Steam 10 USD"], [["Xbox 5"]]));
        Assert.Equal([(1, "Steam 10 USD"), (2, "Xbox 5")], parsed.Rows.Select(r => (r.Row, r.Name)));
    }

    [Fact]
    public void A_sheet_we_cannot_understand_is_refused()
    {
        Assert.Throws<InvalidDataException>(() => SupplierPriceSheet.ReadNames(new FilterSheet(["Qty", "Code"], [["1", "2"]])));
        Assert.Throws<InvalidDataException>(() => SupplierPriceSheet.ReadNames(new FilterSheet(["name"], [])));
        Assert.Throws<InvalidDataException>(() => SupplierPriceSheet.ReadNames(new FilterSheet(["name"],
            Enumerable.Range(0, SupplierPriceSheet.MaxRows + 1).Select(i => (IReadOnlyList<string>)[$"P {i}"]).ToList())));
    }

    [Fact]
    public async Task The_result_sheet_opens_with_name_price_supplier_and_availability()
    {
        var (search, _) = await CreateAsync(Sells("A", Item("Steam 10 USD", 9.25m)), Sells("B", Item("Steam 10 TRY", 0.3m)));
        var rows = await search.MatchAsync(["Steam 10 USD", "Steam 10", "=1+1"]);

        var bytes = new FilterSheetCodec().Write(SupplierPriceSheet.Result(rows), "xlsx", "Prices");
        var back = new FilterSheetCodec().Read(new MemoryStream(bytes), "r.xlsx");

        string Cell(int row, string column) => back.Rows[row][back.Header.ToList().IndexOf(column)];
        Assert.Equal(("Steam 10 USD", "Found", "9.25", "USD", "A", "Available"),
            (Cell(0, "Product name"), Cell(0, "Result"), Cell(0, "Lowest price"), Cell(0, "Currency"), Cell(0, "Supplier"), Cell(0, "Availability")));
        Assert.Equal(("Needs review", "", ""), (Cell(1, "Result"), Cell(1, "Lowest price"), Cell(1, "Supplier")));
        Assert.Contains("Steam 10 TRY", Cell(1, "Other offers"));
        Assert.Equal(("=1+1", "Not found"), (Cell(2, "Product name"), Cell(2, "Result")));
    }
}
