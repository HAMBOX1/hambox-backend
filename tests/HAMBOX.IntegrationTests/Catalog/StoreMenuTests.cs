using HAMBOX.Modules.Catalog.Application.Features.Products.Storefront;
using HAMBOX.Modules.Catalog.Application.Features.StoreMenu;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Navigation;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Catalog.Application.Features.History;
using HAMBOX.SharedKernel.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace HAMBOX.IntegrationTests.Catalog;

/// <summary>The store's menu on SQL Server: what customers see of it, what the admin may save, and undoing that.</summary>
public sealed class StoreMenuTests(CatalogImportHarness harness) : IClassFixture<CatalogImportHarness>, IAsyncLifetime
{
    private readonly Dictionary<string, Guid> categories = [];

    public async Task InitializeAsync()
    {
        await using var db = harness.NewContext();
        await db.StoreMenuItems.ExecuteDeleteAsync();
        if (await db.Categories.AnyAsync(c => c.NameEn == "PlayStation"))
        {
            foreach (var c in await db.Categories.Select(c => new { c.NameEn, c.Id }).ToListAsync())
            {
                categories[c.NameEn] = c.Id;
            }

            return;
        }

        Guid Add(string name, Guid? parent = null, bool active = true)
        {
            var category = Category.Create($"{name} بالعربي", name, name.ToLowerInvariant().Replace(' ', '-'), parent);
            if (!active)
            {
                category.Deactivate();
            }

            db.Add(category);
            return categories[name] = category.Id;
        }

        var ps = Add("PlayStation");
        Guid games = Add("Games", ps), cards = Add("Gift Cards"), psCards = Add("PlayStation Gift Cards", cards);
        Add("Empty", ps);
        Add("Only Drafts", ps);
        var off = Add("Switched Off", active: false);
        Add("Under Off", off);

        var brand = FilterDefinition.Create("brand", "Brand", "البراند");
        var sony = brand.AddValue("Sony", "Sony", "سوني", 0);
        var adidas = brand.AddValue("Adidas", "Adidas", null, 1);
        brand.AddValue("Nobody", "Nobody", null, 2);
        var secret = brand.AddValue("Secret", "Secret", null, 3);
        db.Add(brand);

        Product Sell(string name, Guid category, FilterValue value, bool active = true)
        {
            var product = Product.Create(name, name, "d", "d", 10, category);
            if (active)
            {
                product.Activate();
            }

            var variant = ProductVariant.Create(product.Id, $"S{Guid.NewGuid():N}"[..20], priceOverride: 10);
            variant.Activate();
            db.AddRange(product, variant, ProductFilterValue.Create(product.Id, brand.Id, value.Id));
            return product;
        }

        Sell("Spider-Man", games, sony);
        Sell("PSN 10", psCards, sony);
        Sell("Adidas Card", cards, adidas);
        Sell("Hidden Draft", categories["Only Drafts"], secret, active: false);
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static StoreMenuItemInput Item(string tab, StoreMenuItemContent content, StoreMenuItemInput? under = null) => new(Guid.NewGuid(), tab, under?.Id, content);

    private StoreMenuItemContent To(string category, string? label = null) => new(LabelEn: label, CategoryId: categories[category]);

    private async Task<Result<StoreMenuEditorDto>> TrySaveAsync(string? version, params StoreMenuItemInput[] items)
    {
        await using var db = harness.NewContext();
        return await new SaveStoreMenuCommandHandler(db).Handle(new(version ?? (await EditorAsync()).Version, items), default);
    }

    private async Task<StoreMenuEditorDto> SaveAsync(params StoreMenuItemInput[] items)
    {
        var saved = await TrySaveAsync(null, items);
        Assert.True(saved.IsSuccess, saved.IsFailure ? saved.Error.Description : null);
        return saved.Value;
    }

    private async Task<StoreMenuEditorDto> EditorAsync()
    {
        await using var db = harness.NewContext();
        return (await new GetStoreMenuEditorQueryHandler(db).Handle(new(), default)).Value;
    }

    private async Task<StoreMenuDto> StoreAsync()
    {
        await using var db = harness.NewContext();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        return (await new GetStoreMenuQueryHandler(db, cache).Handle(new(), default)).Value;
    }

    private async Task<string[]> FoundAsync(StoreMenuNodeDto link)
    {
        await using var db = harness.NewContext();
        var context = await StorefrontFilterContext.CreateAsync(db, new StorefrontSelection(
            CategoryIds: link.CategoryId is { } id ? [id] : null, Attributes: link.Filters, Pinned: link.Filters?.Keys.ToList()), null, default);
        return await context.Products().OrderBy(p => p.NameEn).Select(p => p.NameEn).ToArrayAsync();
    }

    /// <summary>"categories: A(B, C); platforms: D".</summary>
    private static string Show(StoreMenuDto menu)
    {
        static string List(IEnumerable<StoreMenuNodeDto> nodes) => string.Join(", ", nodes.Select(n => n.Children.Count == 0 ? n.LabelEn : $"{n.LabelEn}({List(n.Children)})"));
        return string.Join("; ", menu.Tabs.Select(t => $"{t.Key}: {List(t.Items)}").Append($"service: {List(menu.Service)}"));
    }

    // ---------- what customers see ----------

    [Fact]
    public async Task WithoutASavedMenu_TheStoreHasNone() => Assert.Equal("service: ", Show(await StoreAsync()));

    [Fact]
    public async Task EntriesWithNothingBehindThem_AndGroupsLeftEmpty_AreNotShown_AndTheAdminIsToldWhy()
    {
        var group = Item("categories", new(LabelEn: "Group"));
        StoreMenuItemInput empty = Item("categories", To("Empty"), group), drafts = Item("categories", To("Only Drafts"), group), off = Item("categories", To("Under Off"), group);
        var nowhere = Item("categories", new(LabelEn: "Nowhere"));
        var hidden = Item("categories", To("Games", "Hidden") with { IsVisible = false });
        var games = Item("categories", To("Games"));
        var saved = await SaveAsync(group, empty, drafts, off, nowhere, hidden, games, Item("service", new(LabelEn: "Support", Url: "/account/support")));

        Assert.Equal("categories: Games; service: Support", Show(await StoreAsync()));
        Assert.Equal(Show(await StoreAsync()), Show(saved.Preview));
        StoreMenuItemStateDto State(StoreMenuItemInput item) => saved.States.Single(s => s.Id == item.Id);
        Assert.Equal((StoreMenuProblem.Empty, 0), (State(empty).Problem, State(empty).ProductCount));
        Assert.Equal(StoreMenuProblem.Empty, State(drafts).Problem);
        Assert.Equal(StoreMenuProblem.CategoryInactive, State(off).Problem);
        Assert.Equal(StoreMenuProblem.NoTarget, State(nowhere).Problem);
        Assert.Equal((false, StoreMenuProblem.NoTarget), (State(group).IsShown, State(group).Problem));
        Assert.Equal((false, StoreMenuProblem.None), (State(hidden).IsShown, State(hidden).Problem));
        Assert.Equal((true, StoreMenuProblem.None, 1), (State(games).IsShown, State(games).Problem, State(games).ProductCount));
    }

    [Fact]
    public async Task ACategoryLinkWithoutALabel_FollowsTheCategoryName()
    {
        await SaveAsync(Item("categories", To("Gift Cards")), Item("categories", To("Games", "All games")));
        var items = (await StoreAsync()).Tabs.Single().Items;
        Assert.Equal(("Gift Cards", "Gift Cards بالعربي"), (items[0].LabelEn, items[0].LabelAr));
        Assert.Equal(("All games", "All games"), (items[1].LabelEn, items[1].LabelAr)); // never half translated
    }

    [Fact]
    public async Task TheSameProduct_CanBeReachedInSeveralWays_AndStaysOneRecord()
    {
        var sony = new Dictionary<string, IReadOnlyList<string>> { ["brand"] = ["sony"] };
        await SaveAsync(
            Item("categories", To("PlayStation Gift Cards", "By category")),
            Item("platforms", new(LabelEn: "By both", CategoryId: categories["Gift Cards"], Filters: sony)),
            Item("brands", new(StoreMenuItemKind.Brands, LabelEn: "Brands", FilterKey: "brand")));

        var menu = await StoreAsync();
        Assert.Equal(["PSN 10"], await FoundAsync(menu.Tabs[0].Items[0]));
        Assert.Equal(["PSN 10"], await FoundAsync(menu.Tabs[1].Items[0]));
        Assert.Equal(["PSN 10", "Spider-Man"], await FoundAsync(menu.Tabs[2].Items[0].Children.Single(b => b.LabelEn == "Sony")));
        await using var db = harness.NewContext();
        Assert.Equal(1, await db.Products.CountAsync(p => p.NameEn == "PSN 10"));
    }

    [Fact]
    public async Task Brands_AreThoseWithSomethingOnSale_AToZ_WithTheirCategories()
    {
        await SaveAsync(Item("brands", new(StoreMenuItemKind.Brands, LabelEn: "Brands", FilterKey: "brand")));
        // Adidas has one category, so it is a direct link. "Nobody" has no product and "Secret" only a draft.
        Assert.Equal("brands: Brands(Adidas, Sony(Games, PlayStation Gift Cards)); service: ", Show(await StoreAsync()));
    }

    [Fact]
    public async Task ABrandsListOnAFilterThatDoesNotExist_IsHiddenAndFlagged()
    {
        var brands = Item("brands", new(StoreMenuItemKind.Brands, LabelEn: "Brands", FilterKey: "maker"));
        var opens = Item("categories", new(LabelEn: "Go to brands", OpensTab: "brands"));
        var saved = await SaveAsync(brands, opens);

        Assert.Equal("service: ", Show(await StoreAsync()));
        Assert.Equal(StoreMenuProblem.FilterMissing, saved.States.Single(s => s.Id == brands.Id).Problem);
        Assert.Equal((false, StoreMenuProblem.TabEmpty), (saved.States.Single(s => s.Id == opens.Id).IsShown, saved.States.Single(s => s.Id == opens.Id).Problem));
        await using var db = harness.NewContext();
        Assert.False(await db.FilterDefinitions.AnyAsync(f => f.Key == "maker"));
    }

    [Fact]
    public async Task ATimedBanner_ComesAndGoesOnTime_EvenWhileTheCountsAreKept()
    {
        var start = new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
        await SaveAsync(Item("categories", To("Games")),
            Item("categories", new(StoreMenuItemKind.Banner, LabelEn: "Sale", BackgroundColor: "#112233", StartsOnUtc: start, EndsOnUtc: start.AddHours(1))));
        await using var db = harness.NewContext();
        var items = await db.StoreMenuItems.AsNoTracking().ToListAsync();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        async Task<string> At(DateTimeOffset now) => Show((await StoreMenuBuilder.BuildAsync(db, items, cache, now, default)).Menu);

        Assert.Equal("categories: Games; service: ", await At(start.AddSeconds(-1)));
        Assert.Equal("categories: Games, Sale; service: ", await At(start));
        Assert.Equal("categories: Games, Sale; service: ", await At(start.AddMinutes(59)));
        Assert.Equal("categories: Games; service: ", await At(start.AddHours(1)));
    }

    [Fact]
    public async Task AGroupHoldingOnlyABanner_IsNotShown()
    {
        var group = Item("categories", new(LabelEn: "Group"));
        await SaveAsync(group, Item("categories", new(StoreMenuItemKind.Banner, LabelEn: "Sale"), group));
        Assert.Equal("service: ", Show(await StoreAsync()));
    }

    // ---------- showing an empty category on purpose ----------

    [Fact]
    public async Task ACategoryTheAdminWantsShown_IsShownEmpty_WithoutRevealingItsDrafts()
    {
        async Task SetAsync(bool show)
        {
            await using var db = harness.NewContext();
            foreach (var name in new[] { "Only Drafts", "Under Off" })
            {
                (await db.Categories.SingleAsync(c => c.NameEn == name)).SetShowWhenEmpty(show);
            }

            await db.SaveChangesAsync();
        }

        async Task<Guid[]> InPanelAsync()
        {
            await using var db = harness.NewContext();
            return (await StorefrontFilterPanel.BuildAsync(db, await StorefrontFilterContext.CreateAsync(db, new(), null, default), default)).Categories.Select(c => c.Id).ToArray();
        }

        await SaveAsync(Item("categories", To("Only Drafts")), Item("categories", To("Under Off")));
        Assert.Equal("service: ", Show(await StoreAsync()));
        Assert.DoesNotContain(categories["Only Drafts"], await InPanelAsync());
        await SetAsync(true);
        try
        {
            var menu = await StoreAsync();
            Assert.Equal("categories: Only Drafts; service: ", Show(menu)); // not the one under an inactive category
            Assert.Empty(await FoundAsync(menu.Tabs[0].Items[0]));
            Assert.Contains(categories["Only Drafts"], await InPanelAsync());
            Assert.DoesNotContain(categories["Under Off"], await InPanelAsync());
        }
        finally
        {
            await SetAsync(false);
        }
    }

    // ---------- saving ----------

    [Fact]
    public async Task Saving_KeepsTheOrderGiven_AndTheIdentityOfEachItem()
    {
        StoreMenuItemInput a = Item("categories", To("Games", "A")), b = Item("categories", To("Games", "B")), c = Item("categories", To("Games", "C"), a);
        await SaveAsync(a, b, c);
        Assert.Equal("categories: A(C), B; service: ", Show(await StoreAsync()));

        var saved = await SaveAsync(b, a with { Tab = "platforms" }, c with { Tab = "platforms" });
        Assert.Equal("categories: B; platforms: A(C); service: ", Show(await StoreAsync()));
        Assert.Equal([b.Id, a.Id, c.Id], saved.Items.Select(i => i.Id));
        await SaveAsync(b);
        Assert.Equal("categories: B; service: ", Show(await StoreAsync()));
    }

    [Fact]
    public async Task AMenuSomeoneElseChangedMeanwhile_IsNotOverwritten()
    {
        var before = (await EditorAsync()).Version;
        await SaveAsync(Item("categories", To("Games", "Theirs")));
        var late = await TrySaveAsync(before, Item("categories", To("Games", "Mine")));
        Assert.Equal(StoreMenuErrors.ChangedMeanwhile, late.Error);
        Assert.Equal("categories: Theirs; service: ", Show(await StoreAsync()));
    }

    [Theory]
    [InlineData("//evil.example")]
    [InlineData("/\\evil.example")]
    [InlineData("javascript:alert(1)")]
    [InlineData("http://shop.example")]
    [InlineData("https://user@shop.example")]
    [InlineData("products")]
    public async Task AnUnsafeAddress_IsRefused_ForLinksAndPictures(string address)
    {
        Assert.True((await TrySaveAsync(null, Item("categories", new(LabelEn: "X", Url: address)))).IsFailure);
        Assert.True((await TrySaveAsync(null, Item("categories", To("Games") with { ImageUrl = address }))).IsFailure);
    }

    [Fact]
    public async Task AMenuThatMakesNoSense_IsRefused()
    {
        var link = new StoreMenuItemContent(LabelEn: "X", Url: "/products");
        var a = Item("categories", link);
        var b = Item("categories", link, a);
        var c = Item("categories", link, b);
        Assert.True((await TrySaveAsync(null, a, b, c)).IsSuccess);
        async Task RefusedAsync(params StoreMenuItemInput[] items) => Assert.True((await TrySaveAsync(null, items)).IsFailure);
        await RefusedAsync(a, b, c, Item("categories", link, c)); // too deep
        await RefusedAsync(a with { ParentId = b.Id }, b); // in a circle
        await RefusedAsync(a, b with { Tab = "platforms" });
        await RefusedAsync(b);
        await RefusedAsync(a, a);
        await RefusedAsync(Item("games", link));
        await RefusedAsync(Item("categories", link with { LabelEn = " " }));
        await RefusedAsync(Item("categories", link with { CategoryId = categories["Games"] }));
        await RefusedAsync(Item("categories", new(LabelEn: "X", CategoryId: Guid.NewGuid())));
        await RefusedAsync(Item("categories", link with { TextColor = "red" }));
        await RefusedAsync(Item("categories", link with { StartsOnUtc = DateTimeOffset.UtcNow, EndsOnUtc = DateTimeOffset.UtcNow.AddDays(-1) }));
        await RefusedAsync(Item("categories", new(StoreMenuItemKind.Brands, "Brands", FilterKey: "brand")));
        await RefusedAsync(Item("categories", new(LabelEn: "X", OpensTab: "categories")));
        var banner = Item("categories", new(StoreMenuItemKind.Banner, "Sale"));
        await RefusedAsync(banner, Item("categories", link, banner));
    }

    // ---------- undoing ----------

    [Fact]
    public async Task ASave_CanBeUndone_EvenAfterALinkedCategoryIsGone()
    {
        Guid doomed;
        await using (var db = harness.NewContext())
        {
            var category = Category.Create("Doomed", "Doomed", $"doomed-{Guid.NewGuid():N}", null);
            db.Add(category);
            await db.SaveChangesAsync();
            doomed = category.Id;
        }

        var group = Item("categories", new(LabelEn: "Group"));
        StoreMenuItemInput games = Item("categories", To("Games"), group), gone = Item("categories", new(LabelEn: "Doomed", CategoryId: doomed), group);
        await SaveAsync(group, games, gone);
        await SaveAsync(Item("categories", To("Gift Cards")));
        Guid operation;
        await using (var db = harness.NewContext())
        {
            operation = (await db.CatalogOperations.OrderByDescending(o => o.OccurredOnUtc).FirstAsync()).Id;
            db.Remove(await db.Categories.SingleAsync(c => c.Id == doomed));
            await db.SaveChangesAsync();
        }

        await harness.RestoreAsync(new CatalogRestoreRequest(operation));

        var editor = await EditorAsync();
        Assert.Equal([group.Id, games.Id, gone.Id], editor.Items.Select(i => i.Id));
        Assert.Equal("categories: Group(Games); service: ", Show(await StoreAsync()));
        Assert.Equal(StoreMenuProblem.CategoryMissing, editor.States.Single(s => s.Id == gone.Id).Problem);
        Assert.True((await TrySaveAsync(null, editor.Items.ToArray())).IsSuccess); // the dead link does not block later saves
    }

    // ---------- the approved menu ----------

    [Fact]
    public async Task TheApprovedMenu_LinksOnlyWhatItRecognises_AndSavesNothing()
    {
        await using var db = harness.NewContext();
        var (categoriesBefore, filtersBefore) = (await db.Categories.CountAsync(), await db.FilterDefinitions.CountAsync());
        var draft = (await new GetApprovedStoreMenuQueryHandler(db).Handle(new(), default)).Value;

        Assert.Empty((await EditorAsync()).Items);
        Assert.Equal((categoriesBefore, filtersBefore), (await db.Categories.CountAsync(), await db.FilterDefinitions.CountAsync()));
        Assert.Equal(["categories", "platforms", "brands", "service"], draft.Items.Select(i => i.Tab).Distinct());
        Assert.All(draft.Items, i => Assert.False(string.IsNullOrEmpty(i.Content.LabelAr)));
        StoreMenuItemInput At(params string[] path)
        {
            StoreMenuItemInput? at = null;
            foreach (var label in path[1..])
            {
                at = draft.Items.Single(i => i.Tab == path[0] && i.ParentId == at?.Id && i.Content.LabelEn == label);
            }

            return at!;
        }

        Assert.Equal(categories["PlayStation Gift Cards"], At("categories", "Gift Cards", "Gaming Gift Cards", "PlayStation").Content.CategoryId);
        Assert.Equal(categories["Games"], At("platforms", "PlayStation", "Games").Content.CategoryId);
        Assert.Null(At("platforms", "Xbox", "Games").Content.CategoryId); // PlayStation's "Games" is not Xbox's
        Assert.Null(At("platforms", "PC Gaming", "Steam", "Games").Content.CategoryId);
        Assert.Equal("brand", At("brands", "Brands").Content.FilterKey);
        Assert.True((await TrySaveAsync(null, draft.Items.ToArray())).IsSuccess);
    }

    [Fact]
    public async Task TheApprovedMenu_KnowsTheNamesTheStoreAlreadyUses()
    {
        await using var db = harness.NewContext();
        await using var undone = await db.Database.BeginTransactionAsync(); // the other tests share this catalog
        var ids = new Dictionary<string, Guid>();
        Guid Add(string name, Guid? parent = null)
        {
            var category = Category.Create(name, name, $"live-{ids.Count}", parent);
            db.Add(category);
            return ids[name] = category.Id;
        }

        Guid xbox = Add("Xbox"), nintendo = Add("Nintendo"), shops = Add("Shopping & Retail"), razer = Add("Razer"), fire = Add("Free Fire");
        Add("Xbox DLC & Add-ons", xbox);
        Add("Nintendo eShop Gift Cards", nintendo);
        Add("Amazon", shops);
        Add("Razer Gold", razer);
        Add("Garena Free Fire Diamonds", fire);
        Add("Entertainment & Streaming");
        Add("Netflix", ids["Entertainment & Streaming"]);
        Add("Spotify");
        Add("Spotify Gift Cards"); // two that fit: the admin chooses
        await db.FilterDefinitions.Where(f => f.Key == "brand").ExecuteUpdateAsync(set => set.SetProperty(f => f.Key, "brand-service"));
        await db.SaveChangesAsync();

        var draft = (await new GetApprovedStoreMenuQueryHandler(db).Handle(new(), default)).Value;
        string? LinkOf(string path)
        {
            var labels = path.Split(" > ");
            StoreMenuItemInput? at = null;
            foreach (var label in labels[1..])
            {
                at = draft.Items.Single(i => i.Tab == labels[0] && i.ParentId == at?.Id && i.Content.LabelEn == label);
            }

            return ids.FirstOrDefault(c => c.Value == at!.Content.CategoryId).Key;
        }

        Assert.Equal("Shopping & Retail", LinkOf("categories > Gift Cards > Shopping & Retail"));
        Assert.Equal("Amazon", LinkOf("categories > Gift Cards > Shopping & Retail > Amazon"));
        Assert.Equal("Razer Gold", LinkOf("categories > Gift Cards > Gaming Gift Cards > Razer Gold"));
        Assert.Equal("Nintendo eShop Gift Cards", LinkOf("categories > Gift Cards > Gaming Gift Cards > Nintendo")); // not the platform itself
        Assert.Equal("Nintendo eShop Gift Cards", LinkOf("platforms > Nintendo > eShop Cards"));
        Assert.Equal("Xbox DLC & Add-ons", LinkOf("platforms > Xbox > DLC & Game Currency"));
        Assert.Equal("Garena Free Fire Diamonds", LinkOf("platforms > Mobile Gaming > Free Fire > Diamonds"));
        Assert.Equal("Entertainment & Streaming", LinkOf("categories > Entertainment > Streaming & TV"));
        Assert.Equal("Netflix", LinkOf("categories > Subscriptions > Streaming & TV > Netflix"));
        Assert.Null(LinkOf("categories > Gift Cards > Entertainment > Spotify"));
        Assert.Equal("Spotify", LinkOf("categories > Subscriptions > Music > Spotify"));
        Assert.Equal("brand-service", draft.Items.Single(i => i.Tab == "brands").Content.FilterKey);
    }
}
