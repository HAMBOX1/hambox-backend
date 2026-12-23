using HAMBOX.Modules.Catalog.Application.Features.Products.Storefront;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Catalog.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.IntegrationTests.Catalog;

/// <summary>
/// The store's filters on SQL Server: what each choice shows, what it hides and what it counts. One catalog for every test:
/// Xbox (Games, Game Pass, DLC) and PlayStation Games.
/// </summary>
public sealed class StorefrontFilterTests(CatalogImportHarness harness) : IClassFixture<CatalogImportHarness>, IAsyncLifetime
{
    private static readonly Dictionary<string, Guid> Categories = [];
    private static bool seeded;

    public async Task InitializeAsync()
    {
        if (seeded && await harness.NewContext().Products.AnyAsync())
        {
            return;
        }

        seeded = true;
        await using var db = harness.NewContext();
        Guid Add(string name, Guid? parent = null)
        {
            var category = Category.Create(name, name, name.ToLowerInvariant().Replace(' ', '-'), parent);
            db.Add(category);
            return Categories[name] = category.Id;
        }

        var xbox = Add("Xbox");
        Guid games = Add("Xbox Games", xbox), pass = Add("Xbox Game Pass", xbox), dlc = Add("Xbox DLC", xbox), ps = Add("PlayStation");
        Add("Xbox Empty", xbox);

        var filters = new Dictionary<string, (FilterDefinition Filter, Dictionary<string, FilterValue> Values)>();
        void Filter(string key, params string[] values)
        {
            var definition = FilterDefinition.Create(key, key, $"{key}-ar");
            filters[key] = (definition, values.Select((v, i) => definition.AddValue(v, v, null, i)).ToDictionary(v => v.LabelEn));
            db.Add(definition);
        }

        Filter("genre", "Action", "Racing", "Puzzle");
        Filter("duration", "1 Month", "3 Months", "12 Months");
        Filter("region", "Global", "US", "EU");
        Filter("auto-renew", "Yes", "No");

        Product Sell(string name, Guid category, decimal price, params (string Filter, string Value)[] tags)
        {
            var product = Product.Create(name, name, "d", "d", price, category);
            product.Activate();
            db.Add(product);
            db.AddRange(tags.Select(t => ProductFilterValue.Create(product.Id, filters[t.Filter].Filter.Id, filters[t.Filter].Values[t.Value].Id)));
            return product;
        }

        ProductVariant Variant(Product product, decimal price, params (string Filter, string Value)[] own)
        {
            var variant = ProductVariant.Create(product.Id, $"S{Guid.NewGuid():N}"[..20], priceOverride: price);
            variant.Activate();
            foreach (var group in own.GroupBy(o => o.Filter))
            {
                variant.SetFilter(filters[group.Key].Filter.Id, group.Select(o => filters[o.Filter].Values[o.Value].Id).ToList());
            }

            db.Add(variant);
            return variant;
        }

        Variant(Sell("Halo", games, 60, ("genre", "Action"), ("region", "Global")), 60);
        Variant(Sell("Forza", games, 40, ("genre", "Racing"), ("region", "US")), 40);
        Variant(Sell("Halo Pack", dlc, 10, ("genre", "Action"), ("region", "Global")), 10);
        Variant(Sell("Spider-Man", ps, 70, ("genre", "Action"), ("region", "EU")), 70);

        // Its two variants cross: US is only sold for one month, Global only for twelve.
        var ultimate = Sell("Ultimate", pass, 15);
        Variant(ultimate, 15, ("region", "US"), ("duration", "1 Month"));
        Variant(ultimate, 120, ("region", "Global"), ("duration", "12 Months"));
        var core = Sell("Core", pass, 9, ("region", "US"));
        Variant(core, 25, ("duration", "3 Months"));
        Variant(core, 60, ("duration", "12 Months"));

        // Never on the store: a draft, and a variant that is switched off.
        db.Add(Product.Create("مسودة", "Secret draft", "d", "d", 1, pass));
        var hidden = ProductVariant.Create(core.Id, $"S{Guid.NewGuid():N}"[..20]);
        hidden.SetFilter(filters["region"].Filter.Id, [filters["region"].Values["EU"].Id]);
        db.Add(hidden);

        void List(Guid category, params (string Key, string? When, string[]? Values)[] rows) =>
            db.AddRange(rows.Select((r, i) => CategoryFacetSetting.Create(category, r.Key, null, null, i, true, r.When, r.Values)));
        List(CategoryFacetSetting.DefaultCategoryId, ("region", null, null));
        List(games, ("genre", null, null), ("region", null, null));
        List(dlc, ("genre", null, null), ("region", null, null));
        List(pass, ("duration", null, null), ("region", null, null), ("auto-renew", null, null));
        db.Add(CategoryFacetSetting.Create(ps, "genre", null, null, 0, true, isSearchable: true));
        List(xbox, ("genre", null, null), ("duration", "region", ["us"]), ("region", null, null));
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static Dictionary<string, IReadOnlyList<string>> Pick(params (string Key, string Values)[] choices) =>
        choices.ToDictionary(c => c.Key, c => (IReadOnlyList<string>)c.Values.Split(','));

    private static Guid[] In(params string[] names) => names.Select(n => Categories[n]).ToArray();

    private async Task<string[]> FoundAsync(StorefrontSelection selection)
    {
        await using var db = harness.NewContext();
        var context = await StorefrontFilterContext.CreateAsync(db, selection, null, default);
        return await context.Products().OrderBy(p => p.NameEn).Select(p => p.NameEn).ToArrayAsync();
    }

    private async Task<StorefrontFilterPanelDto> PanelAsync(StorefrontSelection selection)
    {
        await using var db = harness.NewContext();
        var panel = await StorefrontFilterPanel.BuildAsync(db, await StorefrontFilterContext.CreateAsync(db, selection, null, default), default);
        Assert.Equal((await FoundAsync(selection)).Length, panel.ResultCount); // the number on the button is what the customer gets
        return panel;
    }

    private static string Show(StorefrontFilterPanelDto panel, string key) =>
        string.Join(", ", panel.Groups.Single(g => g.Key == key).Options.Select(o => $"{o.Label}={o.Count}"));

    private static string[] Keys(StorefrontFilterPanelDto panel) => panel.Groups.Select(g => g.Key).ToArray();

    [Fact]
    public async Task OnlyAFilterTheAdminAskedFor_GetsASearchBox()
    {
        Assert.All((await PanelAsync(new(CategoryIds: In("Xbox Games")))).Groups, g => Assert.False(g.IsSearchable));
        Assert.True((await PanelAsync(new(CategoryIds: In("PlayStation")))).Groups.Single(g => g.Key == "genre").IsSearchable);
    }

    // ---------- one variant has to answer everything ----------

    [Fact]
    public async Task EveryChoice_MustBeTrueOfTheSameVariant()
    {
        var pass = In("Xbox Game Pass");

        Assert.Equal(["Core", "Ultimate"], await FoundAsync(new(CategoryIds: pass, Attributes: Pick(("duration", "12-months")))));
        // Ultimate has a US variant and a 12-month variant, but not a US 12-month one.
        Assert.Equal(["Core"], await FoundAsync(new(CategoryIds: pass, Attributes: Pick(("duration", "12-months"), ("region", "us")))));
        Assert.Equal(["Ultimate"], await FoundAsync(new(CategoryIds: pass, Attributes: Pick(("duration", "12-months"), ("region", "global")))));
    }

    [Fact]
    public async Task ThePriceRange_AppliesToTheSameVariantToo()
    {
        var pass = In("Xbox Game Pass");

        Assert.Equal(["Core"], await FoundAsync(new(CategoryIds: pass, Attributes: Pick(("duration", "12-months")), MaxPrice: 100)));
        var panel = await PanelAsync(new(CategoryIds: pass, Attributes: Pick(("duration", "12-months"))));
        Assert.Equal((60m, 120m), (panel.MinPrice, panel.MaxPrice)); // not the 15 of the one-month variant
    }

    [Fact]
    public async Task TheVariantsThatAnswer_AreNamed_SoACardQuotesTheirPrice()
    {
        await using var db = harness.NewContext();
        var ultimate = await db.Products.SingleAsync(p => p.NameEn == "Ultimate");
        async Task<decimal?[]?> PricesAsync(StorefrontSelection selection)
        {
            var found = await (await StorefrontFilterContext.CreateAsync(db, selection, null, default)).MatchingVariantsAsync([ultimate.Id], default);
            return found is null ? null : await db.ProductVariants.Where(v => found[ultimate.Id].Contains(v.Id)).Select(v => v.PriceOverride).ToArrayAsync();
        }

        Assert.Equal([120m], await PricesAsync(new(CategoryIds: In("Xbox Game Pass"), Attributes: Pick(("duration", "12-months")))));
        Assert.Equal([15m], await PricesAsync(new(MaxPrice: 20)));
        Assert.Null(await PricesAsync(new(CategoryIds: In("Xbox Game Pass")))); // nothing asked of its variants: its usual price
    }

    [Fact]
    public async Task ValuesOfOneFilterAreAlternatives_AndFiltersAddUp()
    {
        Assert.Equal(["Forza", "Halo"], await FoundAsync(new(CategoryIds: In("Xbox Games"), Attributes: Pick(("genre", "action,racing")))));
        Assert.Equal(["Forza"], await FoundAsync(new(CategoryIds: In("Xbox Games"), Attributes: Pick(("genre", "action,racing"), ("region", "us")))));
    }

    // ---------- categories ----------

    [Fact]
    public async Task SeveralCategories_AddUp_AndAChosenCategoryNarrowsItsPlatform()
    {
        Assert.Equal(["Core", "Forza", "Halo", "Halo Pack", "Ultimate"], await FoundAsync(new(CategoryIds: In("Xbox"))));
        Assert.Equal(["Forza", "Halo", "Halo Pack"], await FoundAsync(new(CategoryIds: In("Xbox Games", "Xbox DLC"))));
        Assert.Equal(["Forza", "Halo"], await FoundAsync(new(CategoryIds: In("Xbox", "Xbox Games"))));
    }

    [Fact]
    public async Task TheApprovedJourney_GamesAndGamePass()
    {
        var games = await PanelAsync(new(CategoryIds: In("Xbox Games")));
        Assert.Equal(["genre", "region"], Keys(games));

        var both = await PanelAsync(new(CategoryIds: In("Xbox Games", "Xbox Game Pass")));
        Assert.Equal(["genre", "region", "duration"], Keys(both)); // the union, once each
        Assert.Equal(4, both.ResultCount);

        var year = new StorefrontSelection(CategoryIds: In("Xbox Games", "Xbox Game Pass"), Attributes: Pick(("duration", "12-months")));
        Assert.Equal(["Core", "Ultimate"], await FoundAsync(year)); // no games

        // Game Pass goes: Duration goes with it, and no longer restricts anything.
        var back = year with { CategoryIds = In("Xbox Games") };
        Assert.Equal(["Forza", "Halo"], await FoundAsync(back));
        var panel = await PanelAsync(back);
        Assert.Equal(["genre", "region"], Keys(panel));
        Assert.Empty(panel.AppliedAttributes);
    }

    [Fact]
    public async Task AllItems_OffersOnlyTheGeneralFilters()
    {
        var panel = await PanelAsync(new());

        Assert.Equal(["region"], Keys(panel));
    }

    [Fact]
    public async Task AConditionalFilter_LeavesWithTheChoiceItDependsOn()
    {
        var open = new StorefrontSelection(CategoryIds: In("Xbox"), Attributes: Pick(("region", "us"), ("duration", "3-months")));
        Assert.Equal(["genre", "duration", "region"], Keys(await PanelAsync(open)));
        Assert.Equal(["Core"], await FoundAsync(open));

        var closed = open with { Attributes = Pick(("duration", "3-months")) };
        Assert.Equal(["genre", "region"], Keys(await PanelAsync(closed)));
        Assert.Equal(5, (await FoundAsync(closed)).Length);
    }

    // ---------- filters a menu link comes with ----------

    [Fact]
    public async Task AFilterFromTheMenu_WorksWhereTheListHasNoSuchFilter_AndGoesWhenItIsCleared()
    {
        // The default list has the region only; without the pin the choice is dropped and everything is shown.
        var link = new StorefrontSelection(Attributes: Pick(("genre", "racing")), Pinned: ["Genre"]);
        Assert.Equal(["Forza"], await FoundAsync(link));
        var panel = await PanelAsync(link);
        Assert.Equal(["region", "genre"], Keys(panel)); // there to be widened or cleared
        Assert.Equal("Action=3, Racing=1", Show(panel, "genre"));

        Assert.Equal(["region"], Keys(await PanelAsync(link with { Attributes = null })));
        Assert.True((await FoundAsync(link with { Attributes = null })).Length > 5);
    }

    [Fact]
    public async Task AFilterFromTheMenu_WorksInACategoryWhoseOwnListLacksIt_OrHidesItBehindACondition()
    {
        Assert.Equal(["Halo Pack"], await FoundAsync(new(CategoryIds: In("Xbox DLC"), Attributes: Pick(("genre", "action")), Pinned: ["genre"])));
        Assert.Equal(["Spider-Man"], await FoundAsync(new(CategoryIds: In("PlayStation"), Attributes: Pick(("region", "eu")), Pinned: ["region"])));
        Assert.Equal(["Core"], await FoundAsync(new(CategoryIds: In("Xbox"), Attributes: Pick(("duration", "3-months")), Pinned: ["duration"])));

        // It still goes where nothing at all uses it.
        var gone = await PanelAsync(new(CategoryIds: In("PlayStation"), Attributes: Pick(("duration", "3-months")), Pinned: ["duration"]));
        Assert.Empty(gone.AppliedAttributes);
    }

    // ---------- counts ----------

    [Fact]
    public async Task Counts_AreProducts_UnderTheOtherChoices_AndKeepTheAlternatives()
    {
        var pass = In("Xbox Game Pass");
        var open = await PanelAsync(new(CategoryIds: pass));
        Assert.Equal("1 Month=1, 3 Months=1, 12 Months=2", Show(open, "duration"));
        Assert.Equal("Global=1, US=2", Show(open, "region")); // EU is only on a switched-off variant
        Assert.DoesNotContain("auto-renew", Keys(open)); // on the list, but nothing here uses it

        var year = await PanelAsync(new(CategoryIds: pass, Attributes: Pick(("duration", "12-months"))));
        Assert.Equal("1 Month=1, 3 Months=1, 12 Months=2", Show(year, "duration")); // the alternatives stay open
        Assert.Equal("Global=1, US=1", Show(year, "region")); // US: Core only
    }

    [Fact]
    public async Task AValueWithNothingLeft_StaysAtZero_AndSoDoesAChosenOne()
    {
        var games = In("Xbox Games");
        Assert.Equal("Global=0, US=1", Show(await PanelAsync(new(CategoryIds: games, Attributes: Pick(("genre", "racing")))), "region"));

        var none = await PanelAsync(new(CategoryIds: games, Attributes: Pick(("genre", "racing"), ("region", "global"))));
        Assert.Equal(0, none.ResultCount);
        Assert.Equal("Action=1, Racing=0", Show(none, "genre"));

        // Chosen, but nothing in this category ever has it: still there to be taken off.
        Assert.Equal("Action=1, Racing=1, Puzzle=0", Show(await PanelAsync(new(CategoryIds: games, Attributes: Pick(("genre", "puzzle")))), "genre"));
    }

    [Fact]
    public async Task ASearchThatFindsNothing_KeepsTheChoices()
    {
        var panel = await PanelAsync(new(SearchTerm: "zzzz", CategoryIds: In("Xbox Games"), Attributes: Pick(("genre", "action"))));

        Assert.Equal(["genre"], panel.AppliedAttributes.Keys);
        Assert.Equal("Action=0", Show(panel, "genre"));
    }

    [Fact]
    public async Task CategoryCounts_IncludeWhatIsBelow_FollowTheFilters_AndIgnoreTheChosenCategory()
    {
        var panel = await PanelAsync(new(CategoryIds: In("Xbox Games"), Attributes: Pick(("genre", "action"))));

        var counts = panel.Categories.Where(c => Categories.ContainsValue(c.Id)).ToDictionary(c => Categories.Single(x => x.Value == c.Id).Key, c => c.Count);
        Assert.Equal(new Dictionary<string, int> { ["Xbox"] = 2, ["Xbox Games"] = 1, ["Xbox DLC"] = 1, ["Xbox Game Pass"] = 0, ["PlayStation"] = 1 }, counts);
    }

    // ---------- options, tabs and stock ----------

    [Fact]
    public async Task OptionsOfAProduct_AreFiltersToo_InLogicalOrder_WithTheirArabicNames_OnTheSameVariant()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var db = harness.NewContext();
        var category = Category.Create(tag, tag, tag);
        var product = Product.Create(tag, $"Card {tag}", "d", "d", 5, category.Id);
        product.Activate();
        ProductOptionGroup amount = ProductOptionGroup.Create(product.Id, $"amount-{tag}", "Amount", displayNameAr: "القيمة"),
            store = ProductOptionGroup.Create(product.Id, $"store-{tag}", "Store");
        ProductOption ten = ProductOption.Create(amount.Id, "10", "$10", labelAr: "١٠"), five = ProductOption.Create(amount.Id, "5", "$5"),
            hundred = ProductOption.Create(amount.Id, "100", "$100"), us = ProductOption.Create(store.Id, "us", "US"), uk = ProductOption.Create(store.Id, "uk", "UK");
        db.AddRange(category, product, amount, store, ten, five, hundred, us, uk);
        foreach (var options in new[] { new[] { ten.Id, us.Id }, [five.Id, us.Id], [hundred.Id, uk.Id] })
        {
            var variant = ProductVariant.Create(product.Id, $"S{Guid.NewGuid():N}"[..20]);
            variant.SetOptions(options);
            variant.Activate();
            db.Add(variant);
        }

        db.Add(CategoryFacetSetting.Create(category.Id, amount.Key, null, null, 0, true));
        db.Add(CategoryFacetSetting.Create(category.Id, store.Key, null, null, 1, true));
        await db.SaveChangesAsync();

        var panel = await PanelAsync(new(CategoryIds: [category.Id], Attributes: Pick((store.Key, "us"))));
        Assert.Equal("$5=1, $10=1, $100=0", Show(panel, amount.Key));
        Assert.Equal(("القيمة", "١٠"), (panel.Groups[0].DisplayNameAr, panel.Groups[0].Options[1].LabelAr));
        Assert.Empty(await FoundAsync(new(CategoryIds: [category.Id], Attributes: Pick((store.Key, "us"), (amount.Key, "100")))));

        // The library has a filter of the same key: one filter, both kinds of value.
        var library = FilterDefinition.Create(amount.Key, "Value", null);
        library.AddValue("5", "Five", null, 1);
        var gift = library.AddValue("any", "Any amount", null, 0);
        var other = Product.Create(tag, $"Any {tag}", "d", "d", 5, category.Id);
        other.Activate();
        db.AddRange(library, other, ProductFilterValue.Create(other.Id, library.Id, gift.Id));
        await db.SaveChangesAsync();
        var merged = await PanelAsync(new(CategoryIds: [category.Id]));
        Assert.Equal("Any amount=1, Five=1, $10=1, $100=1", Show(merged, amount.Key));
        Assert.Single(merged.Groups, g => g.Key == amount.Key);
    }

    [Fact]
    public async Task TheTopTabs_AreAppliedBeforeCounting()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var db = harness.NewContext();
        Category cards = Category.Create(tag, $"Gift Cards {tag}", $"c{tag}"), play = Category.Create(tag, $"Play {tag}", $"p{tag}");
        Product card = Product.Create("بطاقة", $"Card {tag}", "d", "d", 5, cards.Id), game = Product.Create("لعبة", $"Game {tag}", "d", "d", 5, play.Id);
        card.Activate();
        game.Activate();
        ProductVariant onSale = ProductVariant.Create(game.Id, $"A{tag}"), plain = ProductVariant.Create(card.Id, $"B{tag}");
        onSale.Activate();
        plain.Activate();
        onSale.SetSale(3m, null, null);
        db.AddRange(cards, play, card, game, onSale, plain);
        await db.SaveChangesAsync();

        Guid[] both = [cards.Id, play.Id];
        Assert.Equal([$"Card {tag}"], await FoundAsync(new(CategoryIds: both, Section: "gift-cards")));
        Assert.Equal([$"Game {tag}"], await FoundAsync(new(CategoryIds: both, Section: "games")));
        Assert.Equal([$"Game {tag}"], await FoundAsync(new(CategoryIds: both, Section: "deals")));
        Assert.Empty(await FoundAsync(new(CategoryIds: both, Section: "subscriptions")));
        Assert.Equal(1, (await PanelAsync(new(CategoryIds: both, Section: "gift-cards"))).ResultCount);
    }

    [Fact]
    public async Task InStockOnly_IsJudgedOnTheVariantThatAnswersTheOtherChoices()
    {
        await using var db = harness.NewContext();
        var month = await db.ProductVariants.Where(v => v.PriceOverride == 15).Select(v => v.Id).SingleAsync(); // Ultimate, US, 1 month
        async Task<StorefrontFilterPanelDto> Panel(params (string, string)[] choices) => await StorefrontFilterPanel.BuildAsync(db,
            await StorefrontFilterContext.CreateAsync(db, new(CategoryIds: In("Xbox Game Pass"), Attributes: Pick(choices), InStockOnly: true),
                (_, _) => Task.FromResult<IReadOnlyCollection<Guid>>([month]), default), default);

        Assert.Equal(1, (await Panel()).ResultCount);
        Assert.Equal("1 Month=1, 3 Months=0, 12 Months=0", Show(await Panel(), "duration"));
        Assert.Equal(0, (await Panel(("duration", "12-months"))).ResultCount);
    }
}
