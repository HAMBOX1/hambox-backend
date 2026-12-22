using HAMBOX.Application.Variants;
using HAMBOX.Modules.Catalog.Application.Features.History;
using HAMBOX.Modules.Catalog.Application.Features.Structure;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.History;
using HAMBOX.Modules.Catalog.Domain.Instructions;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Suppliers.Domain.Suppliers;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.IntegrationTests.Catalog;

/// <summary>Detach, attach, move, split and consolidate on SQL Server, the way the dashboard runs them.</summary>
public sealed class CatalogStructureTests(CatalogImportHarness harness) : IClassFixture<CatalogImportHarness>
{
    /// <summary>
    /// A live "Game Pass" with Region (IN, US) and Duration (1M, 3M): IN 1M (own price), IN 3M (follows the product) and US 1M; and an
    /// empty-handed "India" product and a standalone "Solo" product with one variant and no options.
    /// </summary>
    private sealed record Seeded(string Tag, Guid Pass, Guid In1, Guid In3, Guid Us1, Guid India, Guid Solo, Guid SoloVariant, Guid Category, Guid OtherCategory, Guid Filter, Guid Action, Guid Racing);

    private static ProductOption Option(ProductOptionGroup group, string label, string labelAr, int order)
    {
        var option = group.AddOption(label, label, order);
        option.Update(label, order, null, labelAr);
        return option;
    }

    private async Task<Seeded> SeedAsync()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var db = harness.NewContext();
        Category main = Category.Create("رئيسي", $"Main {tag}", $"main-{tag}"), other = Category.Create("أخرى", $"Other {tag}", $"other-{tag}");
        var pass = Product.Create($"جيم باس {tag}", $"Game Pass {tag}", "وصف", "Pass description", 30m, main.Id);
        pass.SetPurchaseControls(2, null, true);
        pass.Activate();
        var india = Product.Create($"الهند {tag}", $"India {tag}", "وصف", "India description", 5m, other.Id);
        var solo = Product.Create($"سولو {tag}", $"Solo {tag}", "وصف سولو", "Solo description", 12m, other.Id);
        solo.Activate();
        ProductOptionGroup region = ProductOptionGroup.Create(pass.Id, "region", "Region", 0, displayNameAr: "المنطقة"), duration = ProductOptionGroup.Create(pass.Id, "duration", "Duration", 1, displayNameAr: "المدة");
        ProductOption inOption = Option(region, "India", "الهند", 0), us = Option(region, "US", "أمريكا", 1), m1 = Option(duration, "1 Month", "شهر", 0), m3 = Option(duration, "3 Months", "3 شهور", 1);

        ProductVariant Make(Guid product, string sku, decimal? price, int order, params ProductOption[] options)
        {
            var variant = ProductVariant.Create(product, $"{sku}-{tag}", priceOverride: price, sortOrder: order);
            variant.SetOptions(options.Select(o => o.Id));
            variant.Activate();
            return variant;
        }

        ProductVariant in1 = Make(pass.Id, "IN-1M", 9m, 0, inOption, m1), in3 = Make(pass.Id, "IN-3M", null, 1, inOption, m3), us1 = Make(pass.Id, "US-1M", 15m, 2, us, m1),
            soloVariant = Make(solo.Id, "SOLO", null, 0);
        var genre = FilterDefinition.Create($"genre-{tag}", $"Genre {tag}", null);
        FilterValue action = FilterValue.Create(genre.Id, "action", "Action", null, 0), racing = FilterValue.Create(genre.Id, "racing", "Racing", null, 1);
        var guide = ProductInstructions.CreateDraft(pass.Id, null, "Redeem it", "<p>Steps</p>");
        guide.Publish();
        var batch = InventoryBatch.Create(in1.Id, "Batch");
        db.AddRange(main, other, pass, india, solo, region, duration, in1, in3, us1, soloVariant, genre, action, racing, guide,
            ProductFilterValue.Create(pass.Id, genre.Id, action.Id), ProductFilterValue.Create(solo.Id, genre.Id, racing.Id),
            batch, DigitalInventoryCode.Create(in1.Id, batch.Id, $"CODE-{tag}"));
        await db.SaveChangesAsync();
        return new(tag, pass.Id, in1.Id, in3.Id, us1.Id, india.Id, solo.Id, soloVariant.Id, main.Id, other.Id, genre.Id, action.Id, racing.Id);
    }

    private static StructureItem Item(Guid variant, params (string Group, string Value)[] options) => new(variant, options.Select(o => new StructureOption(o.Group, o.Value)).ToList());

    private Task<StructurePlan> PreviewAsync(StructureRequest request) => harness.WithStructureAsync(e => e.PreviewAsync(request, default));

    private async Task<StructureResult> RunAsync(StructureRequest request)
    {
        var plan = await PreviewAsync(request);
        Assert.True(plan.BlockedCount == 0, string.Join(" / ", plan.Rows.SelectMany(r => r.Notes).Concat(plan.Parents.SelectMany(p => p.Notes)).Select(n => n.Text)));
        return await harness.WithStructureAsync(e => e.RunAsync(request, plan.Fingerprint, default));
    }

    private async Task<string> BlockedAsync(StructureRequest request)
    {
        var plan = await PreviewAsync(request);
        Assert.True(plan.BlockedCount > 0);
        var error = await Assert.ThrowsAsync<StructureBlockedException>(() => harness.WithStructureAsync(e => e.RunAsync(request, plan.Fingerprint, default)));
        Assert.Equal("Blocked", error.Code);
        return string.Join(" ", plan.Rows.Where(r => r.Blocked).SelectMany(r => r.Notes).Concat(plan.Parents.Where(p => p.Blocked).SelectMany(p => p.Notes)).Select(n => n.Code));
    }

    private async Task<ProductVariant> VariantAsync(Guid id)
    {
        await using var db = harness.NewContext();
        return await db.ProductVariants.AsNoTracking().Include(v => v.SelectedOptions).Include(v => v.Filters).Include(v => v.FilterValues).Include(v => v.Categories).SingleAsync(v => v.Id == id);
    }

    private async Task<Product> ProductAsync(Guid id)
    {
        await using var db = harness.NewContext();
        return await db.Products.AsNoTracking().Include(p => p.AdditionalCategories).Include(p => p.Images).SingleAsync(p => p.Id == id);
    }

    private async Task<List<string>> LabelsAsync(Guid variantId)
    {
        await using var db = harness.NewContext();
        return await (from link in db.ProductVariantOptions
                      join option in db.ProductOptions on link.OptionId equals option.Id
                      join g in db.ProductOptionGroups on option.OptionGroupId equals g.Id
                      where link.VariantId == variantId
                      orderby g.SortOrder
                      select g.Key + "=" + option.Label).ToListAsync();
    }

    [Fact]
    public async Task Detach_MakesADraftProduct_ThatCarriesTheContent_AndKeepsTheVariantItself()
    {
        var seed = await SeedAsync();
        Guid supplierLink;
        await using (var suppliers = harness.NewSuppliers())
        {
            var supplier = Supplier.Create("S", $"S-{seed.Tag}", "Fake", SupplierAuthenticationType.None, null, 0);
            var link = SupplierProductMapping.Create(supplier.Id, seed.Pass, "EXT", null, null, 4m, "USD", 0, internalProductVariantId: seed.In3);
            supplierLink = link.Id;
            suppliers.AddRange(supplier, link);
            await suppliers.SaveChangesAsync();
        }

        var result = await RunAsync(new(StructureTarget.Separate, [new(seed.In3)]));

        var variant = await VariantAsync(seed.In3);
        var product = await ProductAsync(Assert.Single(result.ProductIds));
        Assert.Equal((product.Id, $"IN-3M-{seed.Tag.ToUpperInvariant()}", ProductVariantStatus.Active), (variant.ProductId, variant.Sku, variant.Status));
        Assert.Empty(variant.SelectedOptions);
        Assert.Equal(30m, variant.PriceOverride ?? product.Price);
        Assert.Equal((ProductStatus.Draft, $"Game Pass {seed.Tag} - India - 3 Months", $"جيم باس {seed.Tag} - الهند - 3 شهور"), (product.Status, product.NameEn, product.NameAr));
        Assert.Equal(("Pass description", seed.Category, 2, true), (product.DescriptionEn, product.CategoryId, product.MaxQuantityPerOrder, product.RequiresManualReview));
        await using var db = harness.NewContext();
        Assert.Equal(seed.Action, (await db.ProductFilterValues.SingleAsync(f => f.ProductId == product.Id)).FilterValueId);
        Assert.Equal("Redeem it", (await db.ProductInstructions.SingleAsync(i => i.ProductId == product.Id && i.IsPublished)).Title);
        await using var check = harness.NewSuppliers();
        Assert.Equal(product.Id, (await check.SupplierProductMappings.SingleAsync(m => m.Id == supplierLink)).InternalProductId);
        Assert.Contains((seed.In3, product.Id), harness.Relocator.Moved);
    }

    [Fact]
    public async Task Detach_CanStayOnSale_OnlyWhenAsked()
    {
        var seed = await SeedAsync();
        var plan = await PreviewAsync(new(StructureTarget.Separate, [new(seed.In1)]));
        Assert.True(plan.Rows[0].LiveBefore && !plan.Rows[0].LiveAfter);
        Assert.Contains(plan.Rows[0].Notes, n => n.Code == "GoesOffline");

        var result = await RunAsync(new(StructureTarget.Separate, [new(seed.In1)], KeepLive: true));
        Assert.Equal(ProductStatus.Active, (await ProductAsync(result.ProductIds[0])).Status);
    }

    [Fact]
    public async Task TheIndiaExample_LeavesOnlyDuration_AndKeepsIdsSkusPricesAndCodes()
    {
        var seed = await SeedAsync();
        await RunAsync(new(StructureTarget.Existing,
            [Item(seed.In1, ("duration", "1 Month")), Item(seed.In3, ("Duration", "3 months"))], TargetProductId: seed.India));

        Assert.Equal(["duration=1 Month"], await LabelsAsync(seed.In1));
        Assert.Equal(["duration=3 Months"], await LabelsAsync(seed.In3));
        ProductVariant first = await VariantAsync(seed.In1), third = await VariantAsync(seed.In3);
        Assert.Equal((seed.India, 9m), (first.ProductId, first.PriceOverride!.Value));
        Assert.Equal((seed.India, 30m), (third.ProductId, third.PriceOverride!.Value));
        await using var db = harness.NewContext();
        Assert.Equal(seed.In1, (await db.DigitalInventoryCodes.SingleAsync(c => c.VariantId == seed.In1)).VariantId);
        Assert.Equal("المدة", (await db.ProductOptionGroups.SingleAsync(g => g.ProductId == seed.India)).DisplayNameAr);
        Assert.Equal(seed.Pass, (await VariantAsync(seed.Us1)).ProductId);
    }

    [Fact]
    public async Task WhatTheNewParentSaysDifferently_IsKeptAsTheVariantsOwn_UnlessToldNotTo()
    {
        var seed = await SeedAsync();
        StructureRequest move = new(StructureTarget.Existing, [Item(seed.In1, ("duration", "1 Month"))], TargetProductId: seed.India);
        Assert.Contains("CategoryId", (await PreviewAsync(move)).Rows[0].KeptFields);
        await RunAsync(move);
        var kept = await VariantAsync(seed.In1);
        Assert.Equal(("Pass description", seed.Category, true, 2), (kept.DescriptionEn, kept.CategoryId, kept.HasOwnLimits, kept.MaxQuantityPerOrder));
        Assert.Equal(seed.Action, Assert.Single(kept.FilterValues).FilterValueId);
        Assert.Null(kept.NameEn);

        await RunAsync(new(StructureTarget.Existing, [Item(seed.In3, ("duration", "3 Months"))], TargetProductId: seed.India, KeepContent: false));
        var follows = await VariantAsync(seed.In3);
        Assert.Equal((null, null, false), (follows.DescriptionEn, follows.CategoryId, follows.HasOwnLimits));
        Assert.Empty(follows.Filters);
    }

    [Fact]
    public async Task Attach_BringsAStandaloneProductsVariant_AndLeavesTheEmptyProductUnlessAskedToArchiveIt()
    {
        var seed = await SeedAsync();
        StructureRequest attach = new(StructureTarget.Existing, [Item(seed.SoloVariant, ("region", "Egypt"), ("duration", "1 Month"))], [seed.Solo], seed.Pass);
        var plan = await PreviewAsync(attach);
        Assert.Contains(plan.Parents, p => p.ProductId == seed.Solo && p.VariantsAfter == 0 && p.StatusAfter == "Active" && p.Notes.Any(n => n.Code == "LeftEmpty"));
        await RunAsync(attach);

        Assert.Equal(["region=Egypt", "duration=1 Month"], await LabelsAsync(seed.SoloVariant));
        Assert.Equal(12m, (await VariantAsync(seed.SoloVariant)).PriceOverride);
        var left = await ProductAsync(seed.Solo);
        Assert.Equal((ProductStatus.Active, (Guid?)seed.Pass), (left.Status, left.MovedToProductId));

        // And back out again, archiving nothing it shouldn't.
        await RunAsync(new(StructureTarget.Existing, [Item(seed.SoloVariant)], TargetProductId: seed.Solo));
        Assert.Null((await ProductAsync(seed.Solo)).MovedToProductId);
        await RunAsync(attach with { ArchiveEmptied = true });
        Assert.Equal(ProductStatus.Archived, (await ProductAsync(seed.Solo)).Status);
    }

    [Fact]
    public async Task Split_CreatesANewParent_WithTheSourcesContent_AndOnlyTheGroupsStillInUse()
    {
        var seed = await SeedAsync();
        var result = await RunAsync(new(StructureTarget.New,
            [Item(seed.In1, ("duration", "1 Month")), Item(seed.In3, ("duration", "3 Months"))], NewParent: new($"Game Pass India {seed.Tag}", "جيم باس الهند")));

        var parent = await ProductAsync(Assert.Single(result.ProductIds));
        Assert.Equal(($"Game Pass India {seed.Tag}", "جيم باس الهند", "Pass description", seed.Category, ProductStatus.Draft),
            (parent.NameEn, parent.NameAr, parent.DescriptionEn, parent.CategoryId, parent.Status));
        await using var db = harness.NewContext();
        Assert.Equal(["duration"], await db.ProductOptionGroups.Where(g => g.ProductId == parent.Id).Select(g => g.Key).ToListAsync());
        var variant = await VariantAsync(seed.In1);
        Assert.Equal((parent.Id, null, null), (variant.ProductId, variant.DescriptionEn, variant.CategoryId));
    }

    [Fact]
    public async Task Consolidate_TakesWholeProducts_WithTheOptionsTheyAlreadyHave()
    {
        var seed = await SeedAsync();
        await RunAsync(new(StructureTarget.Separate, [new(seed.In1), new(seed.In3)]));
        Guid one = (await VariantAsync(seed.In1)).ProductId, three = (await VariantAsync(seed.In3)).ProductId;
        Assert.NotEqual(one, three);

        var result = await RunAsync(new(StructureTarget.New,
            [Item(seed.In1, ("duration", "1 Month")), Item(seed.In3, ("duration", "3 Months"))], [one, three], NewParent: new($"Together {seed.Tag}"), ArchiveEmptied: true));
        Assert.Equal(result.ProductIds[0], (await VariantAsync(seed.In1)).ProductId);
        Assert.Equal(result.ProductIds[0], (await VariantAsync(seed.In3)).ProductId);
        Assert.Equal(ProductStatus.Archived, (await ProductAsync(one)).Status);

        // Without saying anything about options, the ones it has come along.
        await RunAsync(new(StructureTarget.Existing, [new(seed.Us1)], TargetProductId: seed.India));
        Assert.Equal(["region=US", "duration=1 Month"], await LabelsAsync(seed.Us1));
    }

    [Fact]
    public async Task Consolidate_UnderOneOfTheChosenProducts_LetsItsOwnVariantTakePartInTheNewOptions()
    {
        var seed = await SeedAsync();
        var other = (await RunAsync(new(StructureTarget.Separate, [new(seed.In1)]))).ProductIds[0];

        // Being there already is no problem for a product that was chosen as a whole; two variants without a difference are.
        StructureRequest group = new(StructureTarget.Existing, [], [seed.Solo, other], seed.Solo);
        var codes = await BlockedAsync(group);
        Assert.DoesNotContain("AlreadyThere", codes);
        Assert.Contains("SameOptions", codes);

        await RunAsync(group with { Items = [Item(seed.SoloVariant, ("Edition", "Basic")), Item(seed.In1, ("Edition", "Gold"))] });
        Assert.Equal(seed.Solo, (await VariantAsync(seed.In1)).ProductId);
        Assert.Equal(["edition=Basic"], await LabelsAsync(seed.SoloVariant));
        Assert.Equal(["edition=Gold"], await LabelsAsync(seed.In1));

        // Nothing but the target itself: there is nothing to bring together.
        Assert.Equal("Invalid", (await Assert.ThrowsAsync<StructureBlockedException>(() => PreviewAsync(new(StructureTarget.Existing, [], [seed.Solo], seed.Solo)))).Code);
    }

    [Fact]
    public async Task UnsafeMoves_AreBlocked_AndChangeNothing()
    {
        var seed = await SeedAsync();
        // Two variants with the same options.
        Assert.Contains("SameOptions", await BlockedAsync(new(StructureTarget.Existing, [Item(seed.In1, ("duration", "1 Month")), Item(seed.In3, ("duration", "1 Month"))], TargetProductId: seed.India)));
        Assert.Contains("SameOptions", await BlockedAsync(new(StructureTarget.Existing, [Item(seed.SoloVariant, ("region", "US"), ("duration", "1 Month"))], TargetProductId: seed.Pass)));
        // A choice is missing.
        Assert.Contains("MissingOptions", await BlockedAsync(new(StructureTarget.Existing, [Item(seed.SoloVariant, ("region", "US"))], TargetProductId: seed.Pass)));
        // A group the variants already there have no choice for.
        Assert.Contains("OthersIncomplete", await BlockedAsync(new(StructureTarget.Existing,
            [Item(seed.SoloVariant, ("region", "EU"), ("duration", "1 Month"), ("edition", "Gold"))], TargetProductId: seed.Pass)));
        // Would go live for nothing.
        await using (var db = harness.NewContext())
        {
            await db.Products.Where(p => p.Id == seed.Solo).ExecuteUpdateAsync(s => s.SetProperty(p => p.Price, 0m));
        }

        Assert.Contains("LiveVariantNeedsPrice", await BlockedAsync(new(StructureTarget.Existing, [Item(seed.SoloVariant, ("region", "EU"), ("duration", "1 Month"))], TargetProductId: seed.Pass)));
        // A product without a variant has nothing that can move.
        Assert.Contains("NoVariant", await BlockedAsync(new(StructureTarget.Existing, [], [seed.India], seed.Pass)));

        Assert.Equal(seed.Pass, (await VariantAsync(seed.In1)).ProductId);
        Assert.Equal(seed.Solo, (await VariantAsync(seed.SoloVariant)).ProductId);
        await using var check = harness.NewContext();
        Assert.Equal(2, await check.ProductOptionGroups.CountAsync(g => g.ProductId == seed.Pass));
        Assert.Empty(await check.ProductOptionGroups.Where(g => g.ProductId == seed.India).ToListAsync());
    }

    [Fact]
    public async Task MembersOnlyProducts_DontLeakIntoOpenOnes()
    {
        var seed = await SeedAsync();
        harness.Relocator.Terms[seed.Pass] = new ProductTerms([Guid.NewGuid()], 1, 1);
        Assert.Contains("MembersOnly", await BlockedAsync(new(StructureTarget.Existing, [Item(seed.In1, ("duration", "1 Month"))], TargetProductId: seed.India)));

        // A new product can't be published before someone sets who may buy it.
        var plan = await PreviewAsync(new(StructureTarget.Separate, [new(seed.In1)], KeepLive: true));
        Assert.False(plan.Rows[0].LiveAfter);
        Assert.Contains(plan.Rows[0].Notes, n => n.Code == "MembersOnlyDraft");
        Assert.Contains(plan.Rows[0].Notes, n => n.Code == "TermsStay");
    }

    [Fact]
    public async Task RearrangingWithinAProduct_ReplacesOptions_WithoutTouchingTheRest()
    {
        var seed = await SeedAsync();
        await RunAsync(new(StructureTarget.Existing, [Item(seed.Us1, ("region", "Canada"), ("duration", "3 Months"))], TargetProductId: seed.Pass));
        Assert.Equal(["region=Canada", "duration=3 Months"], await LabelsAsync(seed.Us1));
        var variant = await VariantAsync(seed.Us1);
        Assert.Equal((seed.Pass, 15m, null), (variant.ProductId, variant.PriceOverride!.Value, variant.DescriptionEn));
    }

    [Fact]
    public async Task AStalePreview_IsRefused_AndARestorePutsEverythingBack()
    {
        var seed = await SeedAsync();
        StructureRequest move = new(StructureTarget.Existing, [Item(seed.In1, ("duration", "1 Month"))], TargetProductId: seed.India);
        var plan = await PreviewAsync(move);
        Assert.Equal(seed.Pass, (await VariantAsync(seed.In1)).ProductId);
        await using (var db = harness.NewContext())
        {
            (await db.ProductVariants.SingleAsync(v => v.Id == seed.In1)).SetPriceOverride(11m);
            await db.SaveChangesAsync();
        }

        Assert.Equal("Stale", (await Assert.ThrowsAsync<StructureBlockedException>(() => harness.WithStructureAsync(e => e.RunAsync(move, plan.Fingerprint, default)))).Code);

        var before = await LabelsAsync(seed.In1);
        var result = await RunAsync(move);
        await using (var db = harness.NewContext())
        {
            var operation = await db.CatalogOperations.SingleAsync(o => o.Id == result.OperationId);
            Assert.Equal(CatalogOperationSource.Manual, operation.Source);
        }

        var outcome = await harness.RestoreAsync(new CatalogRestoreRequest(result.OperationId!.Value, CatalogRestoreScope.Operation));
        Assert.Equal(0, outcome.Skipped);
        var back = await VariantAsync(seed.In1);
        Assert.Equal((seed.Pass, 11m, null, null, false), (back.ProductId, back.PriceOverride!.Value, back.DescriptionEn, back.CategoryId, back.HasOwnLimits));
        Assert.Equal(before, await LabelsAsync(seed.In1));
        Assert.Empty(back.Filters);
    }

    [Fact]
    public async Task UndoingADetach_BringsTheVariantHome_AndRemovesTheNewProduct()
    {
        var seed = await SeedAsync();
        var result = await RunAsync(new(StructureTarget.Separate, [new(seed.In3)]));
        await harness.RestoreAsync(new CatalogRestoreRequest(result.OperationId!.Value, CatalogRestoreScope.Operation));
        Assert.Equal(seed.Pass, (await VariantAsync(seed.In3)).ProductId);
        Assert.Equal(["region=India", "duration=3 Months"], await LabelsAsync(seed.In3));
        await using var db = harness.NewContext();
        Assert.False(await db.Products.AnyAsync(p => p.Id == result.ProductIds[0]));
    }
}
