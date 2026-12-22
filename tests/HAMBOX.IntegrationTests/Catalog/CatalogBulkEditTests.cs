using System.Diagnostics;
using HAMBOX.Modules.Catalog.Application.Features.BulkEdit;
using HAMBOX.Modules.Catalog.Domain.BulkEdit;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Collections;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.History;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Catalog.Infrastructure.History;
using HAMBOX.Modules.Catalog.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace HAMBOX.IntegrationTests.Catalog;

/// <summary>Bulk edit on SQL Server, previewed and run the way the dashboard and the background worker do it.</summary>
public sealed class CatalogBulkEditTests(CatalogImportHarness harness, ITestOutputHelper output) : IClassFixture<CatalogImportHarness>
{
    /// <summary>A live product at 20 with a variant priced 10 on its own ("own") and one that follows the product ("follows").</summary>
    private sealed record Seeded(
        string Tag, Guid ProductId, Guid OwnId, Guid FollowsId, Guid CategoryId, Guid OtherCategoryId, Guid InternalId, Guid OtherInternalId, string FilterKey, string SingleKey);

    private async Task<Seeded> SeedAsync(ProductStatus status = ProductStatus.Active, decimal price = 20m)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var db = harness.NewContext();
        Category main = Category.Create("فئة", $"Main {tag}", $"main-{tag}"), other = Category.Create("أخرى", $"Other {tag}", $"other-{tag}");
        ProductCollection first = ProductCollection.Create($"First {tag}"), second = ProductCollection.Create($"Second {tag}");
        var product = Product.Create($"لعبة {tag}", $"Game {tag}", "وصف", "Description", price, main.Id);
        product.SetCollections([first.Id]);
        ProductVariant own = ProductVariant.Create(product.Id, $"OWN-{tag}", priceOverride: 10m, sortOrder: 1), follows = ProductVariant.Create(product.Id, $"FOL-{tag}", sortOrder: 2);
        own.SetCostPrice(6m);
        if (status == ProductStatus.Active)
        {
            product.Activate();
            own.Activate();
            follows.Activate();
        }

        FilterDefinition genre = FilterDefinition.Create($"genre-{tag}", $"Genre {tag}", null), region = FilterDefinition.Create($"region-{tag}", $"Region {tag}", null);
        db.Entry(region).Property(r => r.IsMultiSelect).CurrentValue = false;
        var action = FilterValue.Create(genre.Id, "action", "Action", null, 0);
        var eu = FilterValue.Create(region.Id, "eu", "EU", null, 0);
        db.AddRange(main, other, first, second, product, own, follows, genre, region, action, eu,
            FilterValue.Create(genre.Id, "racing", "Racing", null, 1), FilterValue.Create(region.Id, "us", "US", null, 1),
            ProductFilterValue.Create(product.Id, genre.Id, action.Id), ProductFilterValue.Create(product.Id, region.Id, eu.Id));
        await db.SaveChangesAsync();
        return new(tag, product.Id, own.Id, follows.Id, main.Id, other.Id, first.Id, second.Id, genre.Key, region.Key);
    }

    private static BulkEditRequest Edit(Seeded seed, BulkEditScope scope, params BulkEditChange[] changes) => new(new BulkEditSelection([seed.ProductId]), scope, changes);

    private async Task<(Product Product, ProductVariant Own, ProductVariant Follows)> ReadAsync(Seeded seed)
    {
        await using var db = harness.NewContext();
        var variants = await db.ProductVariants.AsNoTracking().Where(v => v.ProductId == seed.ProductId).ToListAsync();
        return (await db.Products.AsNoTracking().Include(p => p.AdditionalCategories).Include(p => p.Collections).SingleAsync(p => p.Id == seed.ProductId),
            variants.Single(v => v.Id == seed.OwnId), variants.Single(v => v.Id == seed.FollowsId));
    }

    /// <summary>Every field of this product, its variants and its links.</summary>
    private async Task<List<string>> StateAsync(Seeded seed)
    {
        await using var db = harness.NewContext();
        List<object> rows =
        [
            .. await db.Products.Where(p => p.Id == seed.ProductId).ToListAsync(), .. await db.ProductVariants.Where(v => v.ProductId == seed.ProductId).ToListAsync(),
            .. await db.ProductCategories.Where(c => c.ProductId == seed.ProductId).ToListAsync(), .. await db.ProductCollectionItems.Where(c => c.ProductId == seed.ProductId).ToListAsync(),
            .. await db.ProductFilterValues.Where(f => f.ProductId == seed.ProductId).ToListAsync(),
        ];
        return rows.SelectMany(r =>
        {
            var entry = db.Entry(r);
            return CatalogHistoryModel.Properties(entry.Metadata).Where(p => !CatalogHistoryModel.Stamps.Contains(p.Name))
                .Select(p => $"{entry.Metadata.ClrType.Name}.{CatalogHistoryModel.Key(entry)}.{p.Name}={CatalogHistoryModel.ToJson(p, entry.Property(p.Name).CurrentValue)?.ToJsonString()}");
        }).Order(StringComparer.Ordinal).ToList();
    }

    private static async Task<CatalogBulkEditRun> Completed(Task<CatalogBulkEditRun> running)
    {
        var run = await running;
        Assert.True(run.Status == CatalogBulkEditStatus.Completed, run.Error);
        return run;
    }

    [Fact]
    public async Task APreview_SavesNothing_AndTheRunDoesExactlyWhatItShowed()
    {
        var seed = await SeedAsync();
        var before = await StateAsync(seed);
        var request = Edit(seed, BulkEditScope.Both,
            new("price", BulkEditAction.IncreasePercent, 10m), new("lowStockThreshold", BulkEditAction.Set, 7m), new("badge", BulkEditAction.Set, Values: ["Hot", "رائج"]),
            new("additionalCategories", BulkEditAction.Add, Values: [seed.OtherCategoryId.ToString()]));

        var plan = await harness.PreviewBulkEditAsync(request);
        Assert.Equal(before, await StateAsync(seed));

        var run = await Completed(harness.RunBulkEditAsync(request, plan.Fingerprint));
        await using var db = harness.NewContext();
        var recorded = await CatalogImportHarness.Reader(db, seesCosts: true).ChangesAsync(run.OperationId!.Value, null, 1, 200, CancellationToken.None);
        var shown = plan.Rows.SelectMany(r => r.Fields).Where(f => f.Name != "ProductCategory").Select(f => $"{f.Name}:{f.Before}>{f.After}").Order().ToList();
        Assert.Equal(shown, recorded.Items.Where(i => i.EntityType != "ProductCategory").SelectMany(i => i.Fields).Select(f => $"{f.Name}:{f.Before}>{f.After}").Order());
        Assert.Contains(plan.Rows.SelectMany(r => r.Fields), f => f == new HAMBOX.Modules.Catalog.Application.Features.History.CatalogChangeFieldDto("ProductCategory", null, $"Other {seed.Tag}"));

        // Nothing but the chosen fields moved.
        var touched = (await StateAsync(seed)).Except(before).Select(l => l.Split('=')[0].Split('.')[^1]).Distinct().Order().ToList();
        Assert.Equal(["BadgeTextAr", "BadgeTextEn", "CategoryId", "Id", "LowStockThreshold", "Price", "PriceOverride", "ProductId"], touched);
        Assert.Equal((CatalogOperationSource.Bulk, "BulkEdit", "admin-1"), await db.CatalogOperations.Where(o => o.Id == run.OperationId).Select(o => new ValueTuple<CatalogOperationSource, string, string?>(o.Source, o.Name, o.UserId)).SingleAsync());
    }

    [Fact]
    public async Task ProductsAndVariantsTogether_MoveAFollowingVariantOnce()
    {
        var seed = await SeedAsync();
        var request = Edit(seed, BulkEditScope.Both, new BulkEditChange("price", BulkEditAction.IncreasePercent, 10m));

        var plan = await harness.PreviewBulkEditAsync(request);
        await Completed(harness.RunBulkEditAsync(request, plan.Fingerprint));

        var (product, own, follows) = await ReadAsync(seed);
        Assert.Equal((22m, 11m, null), (product.Price, own.PriceOverride, follows.PriceOverride));
        Assert.Contains(plan.Rows.Single(r => r.Id == seed.FollowsId).Notes, n => n.Code == "FollowsProduct");
    }

    private async Task<ProductVariant> VariantAsync(Guid id)
    {
        await using var db = harness.NewContext();
        return await db.ProductVariants.AsNoTracking().Include(v => v.Categories).Include(v => v.Collections).Include(v => v.Filters).Include(v => v.FilterValues).SingleAsync(v => v.Id == id);
    }

    private static BulkEditChange[] Content(Seeded seed) =>
    [
        new("name", BulkEditAction.Replace, Text: "Title", Key: "game"), new("descriptionEn", BulkEditAction.Set, Text: "New"), new("descriptionAr", BulkEditAction.Set, Text: "جديد"),
        new("category", BulkEditAction.Set, Values: [seed.OtherCategoryId.ToString()]), new("additionalCategories", BulkEditAction.Add, Values: [seed.CategoryId.ToString()]),
        new("internalCategories", BulkEditAction.Add, Values: [seed.OtherInternalId.ToString()]), new("filter", BulkEditAction.Add, Key: seed.FilterKey, Values: ["racing"]),
        new("maxPerOrder", BulkEditAction.Set, 2m), new("manualReview", BulkEditAction.Set, Text: "true"),
    ];

    [Fact]
    public async Task VariantsAlone_GetContentOfTheirOwn_FollowAgain_AndAreUndone()
    {
        var seed = await SeedAsync();
        var untouched = await StateAsync(seed);
        var request = Edit(seed, BulkEditScope.Variants, [.. Content(seed), new("variantDescriptionAr", BulkEditAction.Set, Text: "<p>ملاحظة</p>")]);
        var plan = await harness.PreviewBulkEditAsync(request);
        Assert.Contains(plan.Rows.Single(r => r.Id == seed.OwnId).Fields, f => f == new HAMBOX.Modules.Catalog.Application.Features.History.CatalogChangeFieldDto("VariantCollectionItem", null, $"Second {seed.Tag}"));
        var run = await Completed(harness.RunBulkEditAsync(request, plan.Fingerprint));

        var own = await VariantAsync(seed.OwnId);
        Assert.Equal(($"Title {seed.Tag}", "New", "جديد", "<p>ملاحظة</p>", (Guid?)seed.OtherCategoryId), (own.NameEn, own.DescriptionEn, own.DescriptionAr, own.AdditionalDescriptionAr, own.CategoryId));
        Assert.Null(own.NameAr); // nothing to replace in it
        Assert.Equal([seed.CategoryId], own.Categories.Select(c => c.CategoryId));
        Assert.Equal(new[] { seed.InternalId, seed.OtherInternalId }.Order(), own.Collections.Select(c => c.CollectionId).Order());
        Assert.Equal((1, 2), (own.Filters.Count, own.FilterValues.Count));
        Assert.Equal((true, 2, true), (own.HasOwnLimits, own.MaxQuantityPerOrder, own.RequiresManualReview));
        var (product, _, _) = await ReadAsync(seed);
        Assert.Equal(($"Game {seed.Tag}", "Description", seed.CategoryId, (int?)null), (product.NameEn, product.DescriptionEn, product.CategoryId, product.MaxQuantityPerOrder));

        await Completed(harness.RunBulkEditAsync(Edit(seed, BulkEditScope.Variants,
            [.. new[] { "name", "descriptionEn", "descriptionAr", "category", "additionalCategories", "internalCategories", "maxPerOrder" }.Select(f => new BulkEditChange(f, BulkEditAction.Inherit)),
                new("filter", BulkEditAction.Inherit, Key: seed.FilterKey), new("variantDescriptionAr", BulkEditAction.Clear)])));
        own = await VariantAsync(seed.OwnId);
        Assert.Equal((null, null, null, null, null), (own.NameEn, own.DescriptionEn, own.DescriptionAr, own.AdditionalDescriptionAr, own.CategoryId));
        Assert.Equal((false, false, false, 0, 0, 0), (own.HasOwnCategories, own.HasOwnCollections, own.HasOwnLimits, own.Categories.Count, own.Collections.Count, own.Filters.Count + own.FilterValues.Count));

        await harness.RestoreAsync(new(run.OperationId!.Value));
        Assert.Equal(untouched, await StateAsync(seed));
    }

    [Fact]
    public async Task ProductsAndVariantsTogether_LeaveAFollowingVariantFollowing()
    {
        var seed = await SeedAsync();
        await using (var db = harness.NewContext())
        {
            var variant = await db.ProductVariants.SingleAsync(v => v.Id == seed.OwnId);
            variant.SetDescriptions("Mine", null);
            variant.SetCollections([]);
            await db.SaveChangesAsync();
        }

        await Completed(harness.RunBulkEditAsync(Edit(seed, BulkEditScope.Both, Content(seed))));
        var follows = await VariantAsync(seed.FollowsId);
        Assert.Equal((null, null, null, false, false, false, 0), (follows.NameEn, follows.DescriptionEn, follows.CategoryId, follows.HasOwnCategories, follows.HasOwnCollections, follows.HasOwnLimits, follows.Filters.Count));
        var own = await VariantAsync(seed.OwnId);
        Assert.Equal(("New", null, null), (own.DescriptionEn, own.DescriptionAr, own.CategoryId));
        Assert.Equal([seed.OtherInternalId], own.Collections.Select(c => c.CollectionId));
        Assert.Equal("New", (await ReadAsync(seed)).Product.DescriptionEn);
    }

    [Fact]
    public async Task VariantsAlone_LeaveTheProductPrice_AndCanFollowItAgain()
    {
        var seed = await SeedAsync();
        await Completed(harness.RunBulkEditAsync(Edit(seed, BulkEditScope.Variants, new BulkEditChange("price", BulkEditAction.DecreasePercent, 50m))));
        var (product, own, follows) = await ReadAsync(seed);
        Assert.Equal((20m, 5m, 10m), (product.Price, own.PriceOverride, follows.PriceOverride));

        await Completed(harness.RunBulkEditAsync(Edit(seed, BulkEditScope.Variants, new BulkEditChange("price", BulkEditAction.Inherit))));
        (_, own, follows) = await ReadAsync(seed);
        Assert.Equal((null, null), (own.PriceOverride, follows.PriceOverride));
    }

    [Fact]
    public async Task AProductPriceNobodyFollows_IsPointedOut_UnlessTheVariantsChangeToo()
    {
        var seed = await SeedAsync();
        await Completed(harness.RunBulkEditAsync(Edit(seed, BulkEditScope.Variants, new BulkEditChange("price", BulkEditAction.Set, 9m))));
        async Task<bool> Noted(BulkEditScope scope) =>
            (await harness.PreviewBulkEditAsync(Edit(seed, scope, new BulkEditChange("price", BulkEditAction.Set, 12m)))).Rows.Single(r => r.Id == seed.ProductId).Notes.Any(n => n.Code == "NoVariantFollows");
        Assert.True(await Noted(BulkEditScope.Products));
        Assert.False(await Noted(BulkEditScope.Both));
    }

    [Fact]
    public async Task OneChosenVariant_LeavesItsSiblingAlone()
    {
        var seed = await SeedAsync();
        var request = new BulkEditRequest(new BulkEditSelection(VariantIds: [seed.OwnId]), BulkEditScope.Variants, [new("sortOrder", BulkEditAction.Set, 9m)]);

        await Completed(harness.RunBulkEditAsync(request));

        var (_, own, follows) = await ReadAsync(seed);
        Assert.Equal((9, 2), (own.SortOrder, follows.SortOrder));
    }

    [Theory]
    [InlineData(BulkEditAction.Set, 7.5, BulkEditRounding.Cents, 7.5)]
    [InlineData(BulkEditAction.IncreaseAmount, 2.25, BulkEditRounding.Cents, 12.25)]
    [InlineData(BulkEditAction.DecreaseAmount, 2.25, BulkEditRounding.Whole, 8)]
    [InlineData(BulkEditAction.IncreasePercent, 15, BulkEditRounding.Ends99, 11.99)]
    [InlineData(BulkEditAction.IncreasePercent, 9.9, BulkEditRounding.Ends99, 10.99)]
    public async Task APrice_MovesAndRoundsAsAsked(BulkEditAction action, double amount, BulkEditRounding rounding, double expected)
    {
        var seed = await SeedAsync();
        await Completed(harness.RunBulkEditAsync(new BulkEditRequest(
            new BulkEditSelection(VariantIds: [seed.OwnId]), BulkEditScope.Variants, [new("price", action, (decimal)amount, Rounding: rounding)])));
        Assert.Equal((decimal)expected, (await ReadAsync(seed)).Own.PriceOverride);
    }

    [Fact]
    public async Task PricesWorkedOutFromThePrice_UseTheNewOne()
    {
        var seed = await SeedAsync();
        await Completed(harness.RunBulkEditAsync(new BulkEditRequest(
            new BulkEditSelection(VariantIds: [seed.OwnId]), BulkEditScope.Variants,
            [new("salePrice", BulkEditAction.PercentOff, 25m), new("elitePrice", BulkEditAction.PercentOff, 10m), new("comparePrice", BulkEditAction.PercentOff, 20m), new("margin", BulkEditAction.Set, 70m)])));

        var (_, own, _) = await ReadAsync(seed);
        Assert.Equal((20m, 15m, 18m, 25m), (own.PriceOverride, own.SalePrice, own.MemberPrice, own.ComparePrice));
    }

    [Fact]
    public async Task OneBlockedRecord_StopsEverything_UntilTheAdminLeavesItOut()
    {
        var seed = await SeedAsync();
        var before = await StateAsync(seed);
        var request = Edit(seed, BulkEditScope.Variants, new("margin", BulkEditAction.Set, 40m), new("sortOrder", BulkEditAction.Set, 5m));

        var plan = await harness.PreviewBulkEditAsync(request);
        Assert.Equal((1, 1), (plan.ChangedCount, plan.BlockedCount));
        var blocked = plan.Rows.Single(r => r.State == BulkEditRowState.Blocked);
        Assert.Equal((seed.FollowsId, "NoCost", 0), (blocked.Id, blocked.Notes.Single().Code, blocked.Fields.Count));

        var refused = await harness.RunBulkEditAsync(request, plan.Fingerprint);
        Assert.Equal(CatalogBulkEditStatus.Failed, refused.Status);
        Assert.Equal(before, await StateAsync(seed));

        var run = await Completed(harness.RunBulkEditAsync(request with { SkipBlocked = true }, plan.Fingerprint));
        var (_, own, follows) = await ReadAsync(seed);
        Assert.Equal((10m, 5, 2), (own.PriceOverride, own.SortOrder, follows.SortOrder)); // the blocked one keeps its sort order too
        Assert.Equal((1, 1), (run.ChangedCount, run.SkippedCount));
    }

    [Fact]
    public async Task APriceDropBelowARunningSale_IsBlocked_OnTheVariantAndOnTheProductItFollows()
    {
        var seed = await SeedAsync();
        await using (var db = harness.NewContext())
        {
            (await db.ProductVariants.SingleAsync(v => v.Id == seed.OwnId)).SetSale(8m, null, null);
            (await db.ProductVariants.SingleAsync(v => v.Id == seed.FollowsId)).SetSale(15m, null, null);
            await db.SaveChangesAsync();
        }

        var plan = await harness.PreviewBulkEditAsync(Edit(seed, BulkEditScope.Both, new BulkEditChange("price", BulkEditAction.DecreasePercent, 50m)));

        Assert.Equal(["FollowerSaleNotBelowPrice", "SaleNotBelowPrice", "SaleNotBelowPrice"], plan.Rows.Select(r => r.Notes.Single().Code).Order());
        Assert.Equal(0, plan.ChangedCount);
    }

    [Fact]
    public async Task WhenAProductCantTakeItsNewPrice_NeitherDoesTheVariantThatFollowsIt()
    {
        var seed = await SeedAsync();
        var plan = await harness.PreviewBulkEditAsync(Edit(seed, BulkEditScope.Both, new BulkEditChange("price", BulkEditAction.DecreaseAmount, 25m)));
        Assert.Equal("ProductBlocked", plan.Rows.Single(r => r.Id == seed.FollowsId).Notes.Single().Code);
        Assert.Equal((0, 3), (plan.ChangedCount, plan.BlockedCount));
    }

    [Fact]
    public async Task AStalePreview_IsRefused_AndARepeatedJobAppliesOnce()
    {
        var seed = await SeedAsync();
        var request = Edit(seed, BulkEditScope.Products, new BulkEditChange("price", BulkEditAction.IncreasePercent, 10m));
        var plan = await harness.PreviewBulkEditAsync(request);
        await using (var db = harness.NewContext())
        {
            (await db.Products.SingleAsync(p => p.Id == seed.ProductId)).ChangePrice(30m);
            await db.SaveChangesAsync();
        }

        var stale = await harness.RunBulkEditAsync(request, plan.Fingerprint);
        Assert.Equal(CatalogBulkEditStatus.Failed, stale.Status);
        Assert.Contains("changed after this edit was checked", stale.Error);
        Assert.Equal(30m, (await ReadAsync(seed)).Product.Price);

        await Completed(harness.RunBulkEditAsync(request, times: 3));
        Assert.Equal(33m, (await ReadAsync(seed)).Product.Price);
    }

    [Fact]
    public async Task AnEditThatChangesNothing_LeavesNoHistory()
    {
        var seed = await SeedAsync();
        var run = await Completed(harness.RunBulkEditAsync(Edit(seed, BulkEditScope.Products,
            new("sortOrder", BulkEditAction.Set, 0m), new("internalCategories", BulkEditAction.Add, Values: [seed.InternalId.ToString()]), new("filter", BulkEditAction.Add, Key: seed.FilterKey, Values: ["action"]))));
        Assert.Equal((0, 1, null), (run.ChangedCount, run.UnchangedCount, run.OperationId));
    }

    [Theory]
    [InlineData(BulkEditAction.Add, "First,Second", "Action,Racing", "US")]
    [InlineData(BulkEditAction.Replace, "Second", "Racing", "US")]
    [InlineData(BulkEditAction.Remove, "First", "Action", "EU")]
    public async Task Links_AreAddedRemovedOrReplaced(BulkEditAction action, string collections, string genres, string region)
    {
        var seed = await SeedAsync();
        await Completed(harness.RunBulkEditAsync(Edit(seed, BulkEditScope.Products,
            new("internalCategories", action, Values: [seed.OtherInternalId.ToString()]), new("filter", action, Key: seed.FilterKey, Values: ["racing"]),
            new("filter", action, Key: seed.SingleKey, Values: ["us"]))));

        await using var db = harness.NewContext();
        var names = await db.ProductCollectionItems.Where(i => i.ProductId == seed.ProductId).Join(db.ProductCollections, i => i.CollectionId, c => c.Id, (_, c) => c.Name).ToListAsync();
        Assert.Equal(collections, string.Join(',', names.Select(n => n.Split(' ')[0]).Order()));
        var tags = await db.ProductFilterValues.Where(i => i.ProductId == seed.ProductId).Join(db.FilterValues, i => i.FilterValueId, v => v.Id, (_, v) => v.LabelEn).ToListAsync();
        Assert.Equal(genres, string.Join(',', tags.Where(t => t.Length > 2).Order()));
        Assert.Equal(region, tags.Single(t => t.Length == 2));
    }

    [Fact]
    public async Task MovingToACategoryItWasListedUnder_KeepsItOnce()
    {
        var seed = await SeedAsync();
        await Completed(harness.RunBulkEditAsync(Edit(seed, BulkEditScope.Products, new BulkEditChange("additionalCategories", BulkEditAction.Add, Values: [seed.OtherCategoryId.ToString()]))));
        await Completed(harness.RunBulkEditAsync(Edit(seed, BulkEditScope.Products, new BulkEditChange("category", BulkEditAction.Set, Values: [seed.OtherCategoryId.ToString()]))));
        var (product, _, _) = await ReadAsync(seed);
        Assert.Equal(seed.OtherCategoryId, product.CategoryId);
        Assert.Empty(product.AdditionalCategories);
    }

    [Fact]
    public async Task Activating_TurnsOnVariantsFirst_AndSaysWhatCantBeBoughtYet()
    {
        var seed = await SeedAsync(ProductStatus.Draft);
        var plan = await harness.PreviewBulkEditAsync(Edit(seed, BulkEditScope.Products, new BulkEditChange("status", BulkEditAction.Activate)));
        Assert.Equal((1, 2), (plan.ChangedCount, plan.DependentCount));
        Assert.Contains(plan.Rows.Single(r => r.Id == seed.ProductId).Notes, n => n.Code == "NothingToDeliver");

        await Completed(harness.RunBulkEditAsync(Edit(seed, BulkEditScope.Both, new BulkEditChange("status", BulkEditAction.Activate))));
        var (product, own, follows) = await ReadAsync(seed);
        Assert.Equal((ProductStatus.Active, ProductVariantStatus.Active, ProductVariantStatus.Active), (product.Status, own.Status, follows.Status));

        await Completed(harness.RunBulkEditAsync(Edit(seed, BulkEditScope.Both, new BulkEditChange("status", BulkEditAction.Deactivate))));
        (product, own, _) = await ReadAsync(seed);
        Assert.Equal((ProductStatus.Inactive, ProductVariantStatus.Inactive, false), (product.Status, own.Status, own.IsVisible));
    }

    [Fact]
    public async Task AVariantWithNoPrice_NeverGoesLive()
    {
        var seed = await SeedAsync(ProductStatus.Draft, price: 0m);
        var both = await harness.PreviewBulkEditAsync(Edit(seed, BulkEditScope.Both, new BulkEditChange("status", BulkEditAction.Activate)));
        Assert.Equal("NeedsPrice", both.Rows.Single(r => r.Id == seed.FollowsId).Notes.Single().Code);

        await Completed(harness.RunBulkEditAsync(Edit(seed, BulkEditScope.Products, new BulkEditChange("status", BulkEditAction.Activate))));
        var (product, own, follows) = await ReadAsync(seed);
        Assert.Equal((ProductStatus.Active, ProductVariantStatus.Active, ProductVariantStatus.Draft), (product.Status, own.Status, follows.Status));
    }

    /// <summary>A live product at zero whose live variants have a price of 10 ("own") and none, but a supplier ("follows").</summary>
    private async Task<Seeded> SeedZeroPricedAsync(ProductStatus status = ProductStatus.Active, bool supplier = true)
    {
        var seed = await SeedAsync(ProductStatus.Draft, price: 0m);
        await using var db = harness.NewContext();
        var follows = await db.ProductVariants.SingleAsync(v => v.Id == seed.FollowsId);
        follows.SetFulfillmentMode(supplier ? FulfillmentMode.SupplierOnly : FulfillmentMode.ManualOnly);
        follows.Activate();
        (await db.ProductVariants.SingleAsync(v => v.Id == seed.OwnId)).Activate();
        if (status == ProductStatus.Active)
        {
            (await db.Products.SingleAsync(p => p.Id == seed.ProductId)).Activate();
        }

        await db.SaveChangesAsync();
        return seed;
    }

    [Fact]
    public async Task ALiveVariant_CantGiveUpItsPrice_ForAProductThatHasNone()
    {
        var seed = await SeedZeroPricedAsync();
        var plan = await harness.PreviewBulkEditAsync(Edit(seed, BulkEditScope.Variants, new BulkEditChange("price", BulkEditAction.Inherit)));
        Assert.Equal((BulkEditRowState.Blocked, "NeedsPrice"), (plan.Rows.Single(r => r.Id == seed.OwnId).State, plan.Rows.Single(r => r.Id == seed.OwnId).Notes.Single().Code));
        Assert.Equal(BulkEditRowState.Unchanged, plan.Rows.Single(r => r.Id == seed.FollowsId).State);
    }

    [Fact]
    public async Task ALiveVariantWithoutAPrice_CantLeaveItsSupplier()
    {
        var seed = await SeedZeroPricedAsync();
        var plan = await harness.PreviewBulkEditAsync(Edit(seed, BulkEditScope.Variants, new BulkEditChange("fulfillment", BulkEditAction.Set, Text: "ManualOnly")));
        Assert.Equal((BulkEditRowState.Blocked, "NeedsPrice"), (plan.Rows.Single(r => r.Id == seed.FollowsId).State, plan.Rows.Single(r => r.Id == seed.FollowsId).Notes.Single().Code));
    }

    [Theory]
    [InlineData(BulkEditScope.Products)]
    [InlineData(BulkEditScope.Both)]
    public async Task AProduct_CantGoLive_WithAVariantThatIsSwitchedOnWithoutAPrice(BulkEditScope scope)
    {
        var seed = await SeedZeroPricedAsync(ProductStatus.Draft, supplier: false);
        var row = (await harness.PreviewBulkEditAsync(Edit(seed, scope, new BulkEditChange("status", BulkEditAction.Activate)))).Rows.Single(r => r.Id == seed.ProductId);
        Assert.Equal((BulkEditRowState.Blocked, "LiveVariantNeedsPrice"), (row.State, row.Notes.Single().Code));
    }

    [Fact]
    public async Task AVariantThatAlreadyHadNoPrice_StillTakesOtherEdits()
    {
        var seed = await SeedZeroPricedAsync(supplier: false);
        await Completed(harness.RunBulkEditAsync(Edit(seed, BulkEditScope.Variants, new BulkEditChange("sortOrder", BulkEditAction.Set, 9m))));
        Assert.Equal(9, (await ReadAsync(seed)).Follows.SortOrder);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APriceSomeoneTypesDuringTheRun_IsNotOverwritten(bool onVariant)
    {
        var seed = await SeedAsync();
        var typed = false;
        await Completed(harness.RunBulkEditAsync(Edit(seed, BulkEditScope.Both, new BulkEditChange("price", BulkEditAction.IncreasePercent, 10m)), beforeSave: async () =>
        {
            await using var other = harness.NewContext();
            await other.Database.OpenConnectionAsync();
            await other.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 500");
            try
            {
                typed = await (onVariant
                    ? other.Database.ExecuteSqlAsync($"UPDATE catalog.ProductVariants SET PriceOverride = 99 WHERE Id = {seed.OwnId}")
                    : other.Database.ExecuteSqlAsync($"UPDATE catalog.Products SET Price = 99 WHERE Id = {seed.ProductId}")) > 0;
            }
            catch (Microsoft.Data.SqlClient.SqlException e) when (e.Number == 1222)
            {
                // It has to wait for the bulk edit, so it lands after it instead of under it.
            }
        }));
        Assert.False(typed, "The other admin's price was saved and then overwritten.");
        var (product, own, _) = await ReadAsync(seed);
        Assert.Equal((22m, 11m), (product.Price, own.PriceOverride));
    }

    [Fact]
    public async Task ArchivedRecords_AreLeftAlone_UnlessAskedFor()
    {
        var seed = await SeedAsync();
        await Completed(harness.RunBulkEditAsync(Edit(seed, BulkEditScope.Products, new BulkEditChange("status", BulkEditAction.Archive))));
        var sort = Edit(seed, BulkEditScope.Both, new BulkEditChange("sortOrder", BulkEditAction.Set, 4m));
        Assert.Equal((3, 0), await harness.PreviewBulkEditAsync(sort) is var p ? (p.SkippedCount, p.ChangedCount) : default);
        Assert.Equal((0, 3), await harness.PreviewBulkEditAsync(sort with { IncludeArchived = true }) is var q ? (q.SkippedCount, q.ChangedCount) : default);

        await Completed(harness.RunBulkEditAsync(Edit(seed, BulkEditScope.Products, new BulkEditChange("status", BulkEditAction.Restore))));
        Assert.Equal(ProductStatus.Draft, (await ReadAsync(seed)).Product.Status);
    }

    [Fact]
    public async Task ARecordWhoseStatusCantChange_StillGetsItsOtherEdits()
    {
        var seed = await SeedAsync(ProductStatus.Draft);
        await Completed(harness.RunBulkEditAsync(Edit(seed, BulkEditScope.Products, new("status", BulkEditAction.Deactivate), new("sortOrder", BulkEditAction.Set, 3m))));
        var (product, _, _) = await ReadAsync(seed);
        Assert.Equal((ProductStatus.Draft, 3), (product.Status, product.SortOrder));
    }

    [Fact]
    public async Task EveryField_CanBeUndoneFromTheHistory()
    {
        var seed = await SeedAsync();
        var before = await StateAsync(seed);
        var run = await Completed(harness.RunBulkEditAsync(Edit(seed, BulkEditScope.Both,
            new("status", BulkEditAction.Deactivate), new("price", BulkEditAction.Set, 40m), new("comparePrice", BulkEditAction.PercentOff, 20m), new("costPrice", BulkEditAction.Set, 3m),
            new("elitePrice", BulkEditAction.Set, 30m), new("salePrice", BulkEditAction.Set, 25m, StartsOn: DateTimeOffset.UtcNow, EndsOn: DateTimeOffset.UtcNow.AddDays(3)),
            new("lowStockThreshold", BulkEditAction.Set, 2m), new("fulfillment", BulkEditAction.Set, Text: "ChatDelivery"), new("deliveryCapacity", BulkEditAction.Set, 50m),
            new("variantDescription", BulkEditAction.Set, Text: "<p>Note</p>"), new("sortOrder", BulkEditAction.Set, 8m), new("name", BulkEditAction.Replace, Text: "Title", Key: "game"),
            new("descriptionEn", BulkEditAction.Set, Text: "New"), new("descriptionAr", BulkEditAction.Set, Text: "جديد"), new("additionalDescriptionEn", BulkEditAction.Set, Text: "More"),
            new("additionalDescriptionAr", BulkEditAction.Set, Text: "المزيد"), new("usageInstructions", BulkEditAction.Set, Text: "<p>How</p>"),
            new("category", BulkEditAction.Set, Values: [seed.OtherCategoryId.ToString()]), new("additionalCategories", BulkEditAction.Replace, Values: [seed.CategoryId.ToString()]),
            new("internalCategories", BulkEditAction.Replace, Values: [seed.OtherInternalId.ToString()]), new("filter", BulkEditAction.Replace, Key: seed.FilterKey, Values: []),
            new("badge", BulkEditAction.Set, Key: "#ff0000", Values: ["New"]), new("maxPerOrder", BulkEditAction.Set, 2m), new("maxPerDay", BulkEditAction.Set, 5m),
            new("manualReview", BulkEditAction.Set, Text: "true"), new("eliteExempt", BulkEditAction.Set, Text: "true"))));

        var (product, own, _) = await ReadAsync(seed);
        Assert.Equal($"Title {seed.Tag}", product.NameEn);
        Assert.Equal((40m, 50m, 3m, 30m, 25m, FulfillmentMode.ChatDelivery, 50), (own.PriceOverride, own.ComparePrice, own.CostPrice, own.MemberPrice, own.SalePrice, own.FulfillmentMode, own.ManualDeliveryCapacity));
        Assert.Equal((2, 5, true, true, "New"), (product.MaxQuantityPerOrder, product.MaxQuantityPerUserPerDay, product.RequiresManualReview, product.ExemptMembersFromPurchaseLimits, product.BadgeTextEn));

        await harness.RestoreAsync(new(run.OperationId!.Value));
        Assert.Equal(before, await StateAsync(seed));
    }

    [Fact]
    public async Task TheRequestIsRefused_WhenItMakesNoSense()
    {
        var seed = await SeedAsync();
        async Task Refused(string expected, BulkEditScope scope, params BulkEditChange[] changes) =>
            Assert.Contains(expected, (await Assert.ThrowsAsync<BulkEditBlockedException>(() => harness.PreviewBulkEditAsync(Edit(seed, scope, changes)))).Message);

        await Refused("at least one field", BulkEditScope.Both);
        await Refused("can't be changed in bulk", BulkEditScope.Both, new BulkEditChange("sku", BulkEditAction.Set, Text: "x"));
        await Refused("listed twice", BulkEditScope.Both, new("price", BulkEditAction.Set, 1m), new("price", BulkEditAction.IncreasePercent, 1m));
        await Refused("either the price or the margin", BulkEditScope.Both, new("price", BulkEditAction.Set, 1m), new("margin", BulkEditAction.Set, 1m));
        await Refused("None of these fields", BulkEditScope.Variants, new BulkEditChange("badge", BulkEditAction.Clear));
        await Refused("price above 0", BulkEditScope.Both, new BulkEditChange("price", BulkEditAction.Set, 0m));
        await Refused("takes one value only", BulkEditScope.Products, new BulkEditChange("filter", BulkEditAction.Replace, Key: seed.SingleKey, Values: ["eu", "us"]));
        await Refused("is not a value of the filter", BulkEditScope.Products, new BulkEditChange("filter", BulkEditAction.Add, Key: seed.FilterKey, Values: ["nope"]));
        await Refused("no longer exists", BulkEditScope.Products, new BulkEditChange("category", BulkEditAction.Set, Values: [Guid.NewGuid().ToString()]));
    }

    [Fact]
    public async Task Permissions_AreAskedPerField()
    {
        var seed = await SeedAsync();
        await using var db = harness.NewContext();
        async Task<bool> Allowed(BulkEditScope scope, string field, BulkEditAction action, params string[] held) =>
            (await harness.BulkEditHandlers(db, held).Handle(new PreviewBulkEditQuery(Edit(seed, scope, new BulkEditChange(field, action, 5m))), CancellationToken.None)).IsSuccess;

        Assert.True(await Allowed(BulkEditScope.Products, "price", BulkEditAction.Set, "Catalog.Products.Edit"));
        Assert.False(await Allowed(BulkEditScope.Both, "price", BulkEditAction.Set, "Catalog.Products.Edit"));
        Assert.False(await Allowed(BulkEditScope.Variants, "margin", BulkEditAction.Set, "Catalog.Inventory.Edit"));
        Assert.False(await Allowed(BulkEditScope.Variants, "costPrice", BulkEditAction.Set, "Catalog.Inventory.Edit"));
        Assert.True(await Allowed(BulkEditScope.Variants, "costPrice", BulkEditAction.Set, "Catalog.Inventory.Edit", "Catalog.Inventory.ViewCosts"));
        Assert.True((await harness.BulkEditHandlers(db).Handle(new StartBulkEditCommand(Edit(seed, BulkEditScope.Products, new BulkEditChange("sortOrder", BulkEditAction.Set, 1m)), "x"), CancellationToken.None)).IsFailure);
    }

    [Fact]
    public async Task TheReport_ListsWhatChangedAndWhatWasLeftOut()
    {
        var seed = await SeedAsync();
        var run = await Completed(harness.RunBulkEditAsync(Edit(seed, BulkEditScope.Variants, new BulkEditChange("margin", BulkEditAction.Set, 40m)) with { SkipBlocked = true }));
        await using var db = harness.NewContext();
        var report = await harness.BulkEditHandlers(db, "Catalog.Inventory.ViewCosts").Handle(new GetBulkEditReportQuery(run.Id), CancellationToken.None);
        var text = System.Text.Encoding.UTF8.GetString(report.Value.Content);
        Assert.Contains($"FOL-{seed.Tag}".ToUpperInvariant(), text);
        Assert.Contains("no cost price", text);
    }

    [Fact]
    public async Task TenThousandRecords_AreCheckedAndChangedInReasonableTime()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        Guid categoryId;
        await using (var db = harness.NewContext())
        {
            var category = Category.Create("كبيرة", $"Big {tag}", $"big-{tag}");
            categoryId = category.Id;
            db.Add(category);
            db.ChangeTracker.AutoDetectChangesEnabled = false;
            for (var i = 0; i < 2000; i++)
            {
                var product = Product.Create("كبير", $"Big {tag} {i}", "و", "d", 20m, category.Id);
                db.Add(product);
                for (var v = 0; v < 4; v++)
                {
                    db.Add(ProductVariant.Create(product.Id, $"B{v}-{tag}-{i}", priceOverride: v == 0 ? null : 10m + v));
                }
            }

            await db.SaveChangesAsync();
        }

        var request = new BulkEditRequest(new BulkEditSelection(SelectAllMatching: true, CategoryId: categoryId), BulkEditScope.Both, [new("price", BulkEditAction.IncreasePercent, 10m), new("sortOrder", BulkEditAction.Set, 3m)]);
        var clock = Stopwatch.StartNew();
        var plan = await harness.PreviewBulkEditAsync(request);
        var checkedIn = clock.Elapsed;
        var run = await Completed(harness.RunBulkEditAsync(request, plan.Fingerprint));
        output.WriteLine($"10,000 records: preview {checkedIn.TotalSeconds:0.0}s, run {(clock.Elapsed - checkedIn).TotalSeconds:0.0}s");
        Assert.Equal((2000, 8000, 10_000), (plan.ProductCount, plan.VariantCount, run.ChangedCount));
        Assert.True(clock.Elapsed < TimeSpan.FromMinutes(2));
    }
}
