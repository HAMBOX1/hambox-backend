using HAMBOX.Modules.Catalog.Application.Features.ImportExport;
using HAMBOX.Modules.Suppliers.Domain.Suppliers;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Collections;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.IntegrationTests.Catalog;

public sealed class CatalogImportExecutionTests(CatalogImportHarness harness, Xunit.Abstractions.ITestOutputHelper output) : IClassFixture<CatalogImportHarness>
{
    private static Dictionary<string, string> Row(params (string Header, string Value)[] cells) =>
        cells.ToDictionary(c => c.Header, c => c.Value);

    private sealed record Seeded(string Tag, Guid ProductId, string ParentSku, Guid[] VariantIds, string[] VariantSkus, string CategorySlug, string SecondSlug, string Internal);

    /// <summary>An Active product with two priced, Active variants (Duration), an extra category and an internal category.</summary>
    private async Task<Seeded> SeedAsync(bool withParentSku = true)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = harness.NewContext();
        var category = Category.Create("فئة", $"Cat {tag}", $"cat-{tag.ToLowerInvariant()}");
        var second = Category.Create("ثانية", $"Second {tag}", $"second-{tag.ToLowerInvariant()}");
        var collection = ProductCollection.Create($"Internal {tag}");
        db.AddRange(category, second, collection);

        var product = Product.Create("اسم", $"Game {tag}", "وصف", "Description", 12.5m, category.Id);
        if (withParentSku)
        {
            product.SetParentSku($"PAR-{tag}");
        }

        product.SetInitialStock(77);
        product.SetParentProduct(true);
        product.SetAdditionalDescription("extra", "إضافي");
        product.SetAdditionalCategories([second.Id]);
        product.SetCollections([collection.Id]);
        product.Activate();
        db.Products.Add(product);

        var group = ProductOptionGroup.Create(product.Id, "Duration", "Duration");
        var one = ProductOption.Create(group.Id, "1 Month", "1 Month");
        var three = ProductOption.Create(group.Id, "3 Months", "3 Months", 1);
        db.AddRange(group, one, three);

        var variants = new[] { one, three }.Select((option, i) =>
        {
            var variant = ProductVariant.Create(product.Id, $"V{i + 1}-{tag}", priceOverride: 10m * (i + 1), comparePrice: 50m, sortOrder: i + 1, lowStockThreshold: 9);
            variant.SetOptions([option.Id]);
            variant.Activate();
            return variant;
        }).ToArray();
        db.ProductVariants.AddRange(variants);
        await db.SaveChangesAsync();
        return new Seeded(tag, product.Id, $"PAR-{tag}", variants.Select(v => v.Id).ToArray(), variants.Select(v => v.Sku).ToArray(), category.Slug, second.Slug, collection.Name);
    }

    /// <summary>Everything an import could touch on a product, as text, so "only the status changed" is one comparison.</summary>
    private async Task<string> SnapshotAsync(Seeded seed, bool withStatus = true)
    {
        await using var db = harness.NewContext();
        var p = await db.Products.AsNoTracking().Include(x => x.AdditionalCategories).Include(x => x.Collections).SingleAsync(x => x.Id == seed.ProductId);
        var variants = await db.ProductVariants.AsNoTracking().Include(v => v.SelectedOptions).Where(v => v.ProductId == seed.ProductId).OrderBy(v => v.Sku).ToListAsync();
        var lines = new List<string>
        {
            $"{p.NameEn}|{p.NameAr}|{p.DescriptionEn}|{p.DescriptionAr}|{p.AdditionalDescriptionEn}|{p.AdditionalDescriptionAr}|{p.Price}|{p.StockQuantity}|{p.CategoryId}|{p.ParentSku}|{p.SortOrder}|{(withStatus ? p.Status : "")}",
            string.Join(',', p.AdditionalCategories.Select(c => c.CategoryId).Order()),
            string.Join(',', p.Collections.Select(c => c.CollectionId).Order()),
            $"groups {await db.ProductOptionGroups.CountAsync(g => g.ProductId == seed.ProductId)} products {await db.Products.CountAsync(x => x.NameEn.Contains(seed.Tag))} categories {await db.Categories.CountAsync()}",
        };
        lines.AddRange(variants.Select(v =>
            $"{v.Id}|{v.Sku}|{v.PriceOverride}|{v.ComparePrice}|{v.CostPrice}|{v.MemberPrice}|{v.SortOrder}|{v.LowStockThreshold}|{v.DescriptionHtml}|{string.Join(',', v.SelectedOptions.Select(o => o.OptionId).Order())}|{(withStatus ? v.Status + "/" + v.IsVisible : "")}"));
        return string.Join('\n', lines);
    }

    // ---------- the reported "out of range" failures ----------

    [Fact]
    public async Task ReimportingAProductThatAlreadyHasItsCategoriesAndOptions_Succeeds()
    {
        var seed = await SeedAsync();
        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", seed.ParentSku), ("NameEN", $"Game {seed.Tag} v2"), ("RecordType", "Parent"), ("VariantGroups", "Duration"),
                ("PrimaryCategory", seed.CategorySlug), ("AdditionalCategories", seed.SecondSlug), ("InternalCategories", seed.Internal)),
            Row(("SKU", seed.VariantSkus[0]), ("RecordType", "Variant"), ("ParentSKU", seed.ParentSku), ("VariantOptions", "Duration=1 Month"), ("Status", "Inactive"))));

        outcome.AssertCompleted();
        await using var db = harness.NewContext();
        Assert.Equal($"Game {seed.Tag} v2", (await db.Products.SingleAsync(p => p.Id == seed.ProductId)).NameEn);
        var variant = await db.ProductVariants.Include(v => v.SelectedOptions).SingleAsync(v => v.Id == seed.VariantIds[0]);
        Assert.Equal(ProductVariantStatus.Inactive, variant.Status);
        Assert.False(variant.IsVisible);
        Assert.Single(variant.SelectedOptions);
    }

    [Fact]
    public async Task AddingACategoryAndChangingAVariantsOption_IsSaved()
    {
        var seed = await SeedAsync();
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using (var db = harness.NewContext())
        {
            db.Categories.Add(Category.Create("ثالثة", $"Third {tag}", $"third-{tag}"));
            await db.SaveChangesAsync();
        }

        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", seed.ParentSku), ("RecordType", "Parent"), ("AdditionalCategories", $"{seed.SecondSlug};third-{tag}")),
            Row(("SKU", seed.VariantSkus[0]), ("RecordType", "Variant"), ("ParentSKU", seed.ParentSku), ("VariantOptions", "Duration=6 Months"))));

        outcome.AssertCompleted();
        await using var check = harness.NewContext();
        Assert.Equal(2, await check.ProductCategories.CountAsync(c => c.ProductId == seed.ProductId));
        var variant = await check.ProductVariants.Include(v => v.SelectedOptions).SingleAsync(v => v.Id == seed.VariantIds[0]);
        var option = await check.ProductOptions.SingleAsync(o => o.Id == variant.SelectedOptions.Single().OptionId);
        Assert.Equal("6 months", option.Value);
    }

    [Fact]
    public async Task StatusOnlySheet_ChangesNothingButTheStatus()
    {
        var seed = await SeedAsync();
        var before = await SnapshotAsync(seed, withStatus: false);

        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", seed.ParentSku), ("RecordType", "Parent"), ("Status", "Inactive")),
            Row(("SKU", seed.VariantSkus[0]), ("RecordType", "Variant"), ("Status", "Inactive")),
            Row(("SKU", seed.VariantSkus[1]), ("RecordType", "Variant"), ("Status", "Archived"))));

        outcome.AssertCompleted();
        Assert.Equal(before, await SnapshotAsync(seed, withStatus: false));
        await using var db = harness.NewContext();
        Assert.Equal(ProductStatus.Inactive, (await db.Products.SingleAsync(p => p.Id == seed.ProductId)).Status);
        Assert.Equal(ProductVariantStatus.Archived, (await db.ProductVariants.SingleAsync(v => v.Id == seed.VariantIds[1])).Status);
        Assert.Equal(3, outcome.Summary!.UpdatedCount);
        Assert.Equal(0, outcome.Summary.CreatedCount);
    }

    [Fact]
    public async Task VariantOnlySheet_FindsAParentByTheShortCodeOurExportWrote()
    {
        var seed = await SeedAsync(withParentSku: false);
        var shortCode = $"P-{seed.ProductId.ToString("N")[..8].ToUpperInvariant()}";

        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", seed.VariantSkus[0]), ("RecordType", "Variant"), ("ParentSKU", shortCode), ("VariantOptions", "Duration=1 Month"), ("SortOrder", "42"))));

        outcome.AssertCompleted();
        await using var db = harness.NewContext();
        var variant = await db.ProductVariants.SingleAsync(v => v.Id == seed.VariantIds[0]);
        Assert.Equal((seed.ProductId, 42), (variant.ProductId, variant.SortOrder));
    }

    [Fact]
    public async Task ASkuHeldByADeletedProduct_IsReportedOnItsRow()
    {
        var seed = await SeedAsync();
        await using (var db = harness.NewContext())
        {
            await db.Products.Where(p => p.Id == seed.ProductId).ExecuteUpdateAsync(s => s.SetProperty(p => p.IsDeleted, true));
        }

        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", seed.ParentSku), ("NameEN", "New one"), ("RecordType", "Parent"), ("PrimaryCategory", seed.CategorySlug))));

        var row = Assert.Single(outcome.Report.Rows, r => r.EntityType == "Product");
        Assert.Equal(CatalogImportRowStatus.Invalid, row.Status);
        Assert.Contains("deleted product", row.Errors.Single());
        Assert.Contains(row.FieldIssues, i => i is { Column: "SKU", IssueType: "DeletedSku" });
    }

    [Fact]
    public async Task ACategorySlugHeldByADeletedCategory_IsReportedOnItsRow()
    {
        var slug = $"gone-{Guid.NewGuid():N}";
        await using (var db = harness.NewContext())
        {
            db.Categories.Add(Category.Create("محذوفة", "Gone", slug));
            await db.SaveChangesAsync();
            await db.Categories.Where(c => c.Slug == slug).ExecuteUpdateAsync(s => s.SetProperty(c => c.IsDeleted, true));
        }

        var outcome = await harness.ImportAsync(
            CatalogImportHarness.Sheet("Categories", Row(("NameEN", "Gone"), ("CategoryKey", "G"), ("Slug", slug))), CatalogImportEntityType.Categories);

        var row = Assert.Single(outcome.Report.Rows);
        Assert.Equal(CatalogImportRowStatus.Invalid, row.Status);
        Assert.Contains("deleted category", row.Errors.Single());
    }

    [Fact]
    public async Task ValuesTooLongForTheDatabase_AreReportedByFieldBeforeExecution()
    {
        var seed = await SeedAsync();
        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", new string('S', 101)), ("NameEN", "Long"), ("RecordType", "Parent"), ("PrimaryCategory", seed.CategorySlug),
                ("AdditionalDescriptionEN", new string('d', 4001))),
            Row(("SKU", new string('V', 101)), ("RecordType", "Variant"), ("ParentSKU", seed.ParentSku), ("VariantOptions", $"Duration={new string('o', 101)}"))));

        string Errors(string type) => string.Join(' ', outcome.Report.Rows.Where(r => r.EntityType == type).SelectMany(r => r.Errors));
        Assert.Contains("SKU must be 100 characters or fewer", Errors("Product"));
        Assert.Contains("AdditionalDescription must be 4,000 characters or fewer", Errors("Product"));
        Assert.Contains("SKU must be 100 characters or fewer", Errors("Variant"));
        Assert.Contains("100 characters or fewer", Errors("VariantOption"));
    }

    // ---------- preview equals execution ----------

    [Fact]
    public async Task InvalidRows_BlockTheWholeImportUnlessPartialIsApproved()
    {
        var seed = await SeedAsync();
        var file = CatalogImportHarness.ProductSheet(
            Row(("SKU", seed.VariantSkus[0]), ("RecordType", "Variant"), ("Status", "Inactive")),
            Row(("SKU", $"NEW-{seed.Tag}"), ("RecordType", "Variant"), ("ParentSKU", "NO-SUCH-PARENT")));
        var before = await SnapshotAsync(seed);

        var blocked = await harness.ImportAsync(file);
        Assert.Equal(CatalogPackageJobStatus.Failed, blocked.Status);
        Assert.Contains("1 row", blocked.Error);
        Assert.Equal(before, await SnapshotAsync(seed));

        var partial = await harness.ImportAsync(file, allowPartial: true);
        Assert.Equal(CatalogPackageJobStatus.Completed, partial.Status);
        Assert.Equal((1, 1), (partial.Summary!.UpdatedCount, partial.Summary.FailedCount));
    }

    [Fact]
    public async Task AnUnknownCategory_IsReportedNotCreated_AndMappingItIsWhatRuns()
    {
        var seed = await SeedAsync();
        var file = CatalogImportHarness.ProductSheet(
            Row(("SKU", $"NEW-{seed.Tag}"), ("NameEN", $"New {seed.Tag}"), ("RecordType", "Parent"), ("PrimaryCategory", $"Typo {seed.Tag}")));

        var unknown = await harness.ImportAsync(file);
        var issue = Assert.Single(unknown.Report.Rows.Single(r => r.EntityType == "Product").FieldIssues);
        Assert.Equal(("CategorySlug", $"Typo {seed.Tag}", "UnknownCategory"), (issue.Column, issue.Value, issue.IssueType));

        var mapped = await harness.ImportAsync(file, corrections: [new("Product", "CategorySlug", $"Typo {seed.Tag}", $"Cat {seed.Tag}")]);
        mapped.AssertCompleted();
        await using var db = harness.NewContext();
        var product = await db.Products.SingleAsync(p => p.ParentSku == $"NEW-{seed.Tag}");
        Assert.Equal(ProductStatus.Draft, product.Status);
        Assert.Equal(seed.CategorySlug, (await db.Categories.SingleAsync(c => c.Id == product.CategoryId)).Slug);
        Assert.False(await db.Categories.AnyAsync(c => c.NameEn == $"Typo {seed.Tag}"));
    }

    [Fact]
    public async Task ApprovingCreateNew_CreatesTheMissingCategoryPath()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var path = $"Root {tag} > Leaf {tag}";
        var outcome = await harness.ImportAsync(
            CatalogImportHarness.ProductSheet(Row(("SKU", $"C-{tag}"), ("NameEN", $"C {tag}"), ("RecordType", "Parent"), ("PrimaryCategory", path))),
            corrections: [new("Product", "CategorySlug", path, path, CreateNew: true)]);

        outcome.AssertCompleted();
        await using var db = harness.NewContext();
        var leaf = await db.Categories.SingleAsync(c => c.NameEn == $"Leaf {tag}");
        Assert.Equal($"Root {tag}", (await db.Categories.SingleAsync(c => c.Id == leaf.ParentId)).NameEn);
        Assert.False(leaf.IsActive); // a category approved from an import stays hidden until someone activates it
    }

    [Fact]
    public async Task MappingAMistypedOption_IsWhatRuns()
    {
        var seed = await SeedAsync();
        var outcome = await harness.ImportAsync(
            CatalogImportHarness.ProductSheet(
                Row(("SKU", seed.VariantSkus[0]), ("RecordType", "Variant"), ("ParentSKU", seed.ParentSku), ("VariantOptions", "Durration=3 Months"), ("Operation", "Update")),
                Row(("SKU", seed.VariantSkus[1]), ("RecordType", "Variant"), ("ParentSKU", seed.ParentSku), ("VariantOptions", "Duration=1 Month"), ("Operation", "Update"))),
            corrections: [new("Variant", "SelectedOptionPairs", "Durration=3 Months", "Duration=3 Months")]);

        outcome.AssertCompleted();
        await using var db = harness.NewContext();
        var variant = await db.ProductVariants.Include(v => v.SelectedOptions).SingleAsync(v => v.Id == seed.VariantIds[0]);
        Assert.Equal("3 months", (await db.ProductOptions.SingleAsync(o => o.Id == variant.SelectedOptions.Single().OptionId)).Value);
        Assert.Equal(1, await db.ProductOptionGroups.CountAsync(g => g.ProductId == seed.ProductId));
    }

    [Fact]
    public async Task ARowOverride_HitsTheRowTheReportNamed()
    {
        var seed = await SeedAsync();
        var file = CatalogImportHarness.ProductSheet(
            Row(("SKU", seed.ParentSku), ("RecordType", "Parent")),
            Row(("SKU", seed.VariantSkus[0]), ("RecordType", "Variant"), ("ParentSKU", seed.ParentSku), ("SortOrder", "11")),
            Row(("SKU", seed.VariantSkus[1]), ("RecordType", "Variant"), ("ParentSKU", seed.ParentSku), ("SortOrder", "12")));
        var preview = await harness.ImportAsync(file, strategy: CatalogDuplicateStrategy.Skip);
        var second = preview.Report.Rows.Single(r => r.Label == seed.VariantSkus[1]);
        Assert.Equal(4, second.RowNumber); // the row number Excel shows

        var outcome = await harness.ImportAsync(file, rowOverrides: [new(second.RowNumber, "Variant", CatalogDuplicateStrategy.Skip)]);

        outcome.AssertCompleted();
        await using var db = harness.NewContext();
        Assert.Equal(11, (await db.ProductVariants.SingleAsync(v => v.Id == seed.VariantIds[0])).SortOrder);
        Assert.Equal(2, (await db.ProductVariants.SingleAsync(v => v.Id == seed.VariantIds[1])).SortOrder);
    }

    [Fact]
    public async Task TheSameValueInTwoGroups_StaysInItsOwnGroup()
    {
        var seed = await SeedAsync();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", $"TW-{tag}"), ("NameEN", $"Two {tag}"), ("RecordType", "Parent"), ("VariantGroups", "Region, Edition"), ("PrimaryCategory", seed.CategorySlug)),
            Row(("SKU", $"TWV-{tag}"), ("RecordType", "Variant"), ("ParentSKU", $"TW-{tag}"), ("VariantOptions", "Region=US; Edition=US"))));

        outcome.AssertCompleted();
        await using var db = harness.NewContext();
        var variant = await db.ProductVariants.Include(v => v.SelectedOptions).SingleAsync(v => v.Sku == $"TWV-{tag}".ToUpperInvariant());
        Assert.Equal(2, variant.SelectedOptions.Count);
    }

    // ---------- identity, moves, idempotency ----------

    private async Task<ProductVariant> VariantAsync(Guid id)
    {
        await using var db = harness.NewContext();
        return await db.ProductVariants.AsNoTracking().Include(v => v.Categories).Include(v => v.Collections).SingleAsync(v => v.Id == id);
    }

    [Fact]
    public async Task AVariantRow_SavesContentOfItsOwn_RoundTrips_AndFollowsAgainWhenCleared()
    {
        var seed = await SeedAsync();
        var first = await harness.ImportAsync(CatalogImportHarness.ProductSheet(Row(
            ("SKU", seed.VariantSkus[0]), ("RecordType", "Variant"), ("NameEN", "Own name"), ("NameAR", "اسم خاص"), ("OwnFields", "NameEN; NameAR"),
            ("DescriptionEN", "Own text"), ("PrimaryCategory", $"Second {seed.Tag}"), ("AdditionalDescriptionAR", "نص"),
            ("InternalCategories", seed.Internal), ("MainImageRef", "/uploads/own.png"))));
        first.AssertCompleted();
        var own = await VariantAsync(seed.VariantIds[0]);
        Assert.Equal(("Own name", "اسم خاص", "Own text", "<p>نص</p>", "/uploads/own.png"), (own.NameEn, own.NameAr, own.DescriptionEn, own.AdditionalDescriptionAr, own.ImageUrl));
        Assert.NotNull(own.CategoryId);
        Assert.False(own.HasOwnCollections); // the same list as its product's, so it goes on following it

        // What the export writes changes nothing when it comes back, for the variant with its own content and the one without.
        var before = await SnapshotAsync(seed);
        var again = await harness.ImportAsync(await harness.ExportAsync(seed.ProductId));
        again.AssertCompleted();
        Assert.Equal(0, again.Report.UpdatedCount);
        Assert.Equal(before, await SnapshotAsync(seed));
        var kept = await VariantAsync(seed.VariantIds[0]);
        Assert.Equal((own.NameEn, own.DescriptionEn, own.CategoryId, own.ImageUrl), (kept.NameEn, kept.DescriptionEn, kept.CategoryId, kept.ImageUrl));
        var plain = await VariantAsync(seed.VariantIds[1]);
        Assert.Equal((null, null, null, false), (plain.NameEn, plain.DescriptionEn, plain.CategoryId, plain.HasOwnCategories));

        // "None" of its own is not the same as following.
        (await harness.ImportAsync(CatalogImportHarness.ProductSheet(Row(
            ("SKU", seed.VariantSkus[0]), ("RecordType", "Variant"), ("AdditionalCategories", "(none)"))))).AssertCompleted();
        Assert.True((await VariantAsync(seed.VariantIds[0])).HasOwnCategories);
        Assert.Equal(0, (await harness.ImportAsync(await harness.ExportAsync(seed.ProductId))).Report.UpdatedCount);

        (await harness.ImportAsync(CatalogImportHarness.ProductSheet(Row(
            ("SKU", seed.VariantSkus[0]), ("RecordType", "Variant"),
            ("ClearFields", "Name; Description; AdditionalDescription; PrimaryCategory; AdditionalCategories; MainImageRef"))))).AssertCompleted();
        var cleared = await VariantAsync(seed.VariantIds[0]);
        Assert.Equal((null, null, null, null, null, null), (cleared.NameEn, cleared.NameAr, cleared.DescriptionEn, cleared.AdditionalDescriptionAr, cleared.CategoryId, cleared.ImageUrl));
        Assert.False(cleared.HasOwnCategories);
    }

    [Fact]
    public async Task AVariantRow_ReportsUnknownCategories_AndANameItWillNotSave()
    {
        var seed = await SeedAsync();
        var bad = await harness.ImportAsync(CatalogImportHarness.ProductSheet(Row(
            ("SKU", seed.VariantSkus[0]), ("RecordType", "Variant"), ("PrimaryCategory", "Nowhere"), ("InternalCategories", "Nobody"))));
        Assert.Contains("Nowhere", bad.Describe());
        Assert.Contains("Nobody", bad.Describe());

        var mapped = await harness.ImportAsync(
            CatalogImportHarness.ProductSheet(Row(("SKU", seed.VariantSkus[0]), ("RecordType", "Variant"), ("PrimaryCategory", "Nowhere"))),
            corrections: [new("Variant", "CategorySlug", "Nowhere", seed.SecondSlug, false)]);
        mapped.AssertCompleted();
        Assert.NotNull((await VariantAsync(seed.VariantIds[0])).CategoryId);

        var renamed = await harness.ImportAsync(CatalogImportHarness.ProductSheet(Row(
            ("SKU", seed.VariantSkus[1]), ("RecordType", "Variant"), ("NameEN", "Something else"), ("VariantOptions", "Duration=3 Months"))));
        renamed.AssertCompleted();
        Assert.Contains(renamed.Report.Warnings, w => w.Contains("OwnFields"));
        Assert.Null((await VariantAsync(seed.VariantIds[1])).NameEn);
    }

    [Fact]
    public async Task ExportThenImportUnchanged_ChangesNothing()
    {
        var seed = await SeedAsync();
        var before = await SnapshotAsync(seed);
        var file = await harness.ExportAsync(seed.ProductId);

        var outcome = await harness.ImportAsync(file);

        outcome.AssertCompleted();
        Assert.Equal(before, await SnapshotAsync(seed));
        Assert.Equal((0, 0), (outcome.Summary!.CreatedCount, outcome.Summary.UpdatedCount));
        Assert.DoesNotContain(outcome.Report.Rows, r => r.Status is not CatalogImportRowStatus.Duplicate);
    }

    [Fact]
    public async Task ImportingTheSameNewSheetTwice_SecondTimeIsANoOp()
    {
        var seed = await SeedAsync();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var file = CatalogImportHarness.ProductSheet(
            Row(("SKU", $"N-{tag}"), ("NameEN", $"N {tag}"), ("RecordType", "Parent"), ("VariantGroups", "Duration"), ("PrimaryCategory", seed.CategorySlug),
                ("DescriptionEN", "Plain text"), ("Status", "Draft")),
            Row(("SKU", $"NV-{tag}"), ("RecordType", "Variant"), ("ParentSKU", $"N-{tag}"), ("VariantOptions", "Duration=1 Month"), ("AdditionalDescriptionEN", "Note & more")));

        (await harness.ImportAsync(file)).AssertCompleted();
        var second = await harness.ImportAsync(file);

        second.AssertCompleted();
        Assert.Equal((0, 0), (second.Summary!.CreatedCount, second.Summary.UpdatedCount));
    }

    [Fact]
    public async Task MovingVariantsToAParentCreatedInTheSameFile_KeepsIdentityAndPrice_WhateverTheRowOrder()
    {
        var seed = await SeedAsync();
        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", seed.VariantSkus[0]), ("RecordType", "Variant"), ("ParentSKU", $"IN-{seed.Tag}"), ("VariantOptions", "Plan=1 Month"), ("Operation", "Move")),
            Row(("SKU", $"IN-{seed.Tag}"), ("NameEN", $"India {seed.Tag}"), ("RecordType", "Parent"), ("VariantGroups", "Plan"), ("PrimaryCategory", seed.CategorySlug))));

        outcome.AssertCompleted();
        await using var db = harness.NewContext();
        var target = await db.Products.SingleAsync(p => p.ParentSku == $"IN-{seed.Tag}");
        var variant = await db.ProductVariants.Include(v => v.SelectedOptions).SingleAsync(v => v.Id == seed.VariantIds[0]);
        Assert.Equal((target.Id, seed.VariantSkus[0], (decimal?)10m, ProductVariantStatus.Active), (variant.ProductId, variant.Sku, variant.PriceOverride, variant.Status));
        var option = await db.ProductOptions.SingleAsync(o => o.Id == variant.SelectedOptions.Single().OptionId);
        Assert.Equal(target.Id, (await db.ProductOptionGroups.SingleAsync(g => g.Id == option.OptionGroupId)).ProductId);
        Assert.Equal(1, outcome.Summary!.MovedCount);
    }

    [Fact]
    public async Task AMistypedOperation_IsAnErrorNotAnAutomaticUpdate()
    {
        var seed = await SeedAsync();
        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", seed.VariantSkus[0]), ("RecordType", "Variant"), ("Operation", "Updte"), ("Status", "Archived"))));

        Assert.Contains("Operation 'Updte'", outcome.Describe());
        Assert.Equal(CatalogPackageJobStatus.Failed, outcome.Status);
    }

    [Fact]
    public async Task ABlankHeaderColumn_DoesNotShiftTheCellsAfterIt()
    {
        var seed = await SeedAsync();
        using var workbook = new ClosedXML.Excel.XLWorkbook();
        var sheet = workbook.Worksheets.Add("Products");
        foreach (var (column, header, value) in new[] { (1, "SKU", seed.VariantSkus[0]), (3, "RecordType", "Variant"), (4, "SortOrder", "33") })
        {
            sheet.Cell(1, column).Value = header;
            sheet.Cell(2, column).Value = value;
        }

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        (await harness.ImportAsync(stream.ToArray())).AssertCompleted();
        await using var db = harness.NewContext();
        Assert.Equal(33, (await db.ProductVariants.SingleAsync(v => v.Id == seed.VariantIds[0])).SortOrder);
    }

    // ---------- modes, approval and what runs is what was shown ----------

    [Theory]
    [InlineData(CatalogImportMode.UpdateOnly, "only updates existing")]
    [InlineData(CatalogImportMode.CreateOnly, "only creates new")]
    public async Task AMode_RefusesTheOtherKindOfRow(CatalogImportMode mode, string message)
    {
        var seed = await SeedAsync();
        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", mode == CatalogImportMode.UpdateOnly ? $"NEW-{seed.Tag}" : seed.ParentSku), ("NameEN", $"X {seed.Tag}"), ("RecordType", "Parent"), ("PrimaryCategory", seed.CategorySlug))),
            mode: mode);

        Assert.Equal(CatalogPackageJobStatus.Failed, outcome.Status);
        Assert.Contains(message, outcome.Describe());
    }

    [Fact]
    public async Task ACatalogThatChangedAfterThePreview_StopsTheImport()
    {
        var seed = await SeedAsync();
        var outcome = await harness.ImportAsync(
            CatalogImportHarness.ProductSheet(Row(("SKU", seed.ParentSku), ("RecordType", "Parent"), ("NameEN", $"From sheet {seed.Tag}"))),
            betweenPreviewAndRun: async () =>
            {
                await using var other = harness.NewContext();
                var product = await other.Products.SingleAsync(p => p.Id == seed.ProductId);
                product.Update(product.NameAr, $"By hand {seed.Tag}", product.DescriptionAr, product.DescriptionEn);
                await other.SaveChangesAsync();
            });

        Assert.Equal(CatalogPackageJobStatus.Failed, outcome.Status);
        Assert.Contains("changed after this file was checked", outcome.Error);
        await using var db = harness.NewContext();
        Assert.Equal($"By hand {seed.Tag}", (await db.Products.SingleAsync(p => p.Id == seed.ProductId)).NameEn);
    }

    [Fact]
    public async Task AJobDeliveredTwice_ImportsOnce()
    {
        var seed = await SeedAsync();
        var outcome = await harness.ImportAsync(
            CatalogImportHarness.ProductSheet(Row(("SKU", $"ONCE-{seed.Tag}"), ("NameEN", $"Once {seed.Tag}"), ("RecordType", "Parent"), ("PrimaryCategory", seed.CategorySlug))),
            runs: 2);

        outcome.AssertCompleted();
        await using var db = harness.NewContext();
        Assert.Equal(1, await db.Products.CountAsync(p => p.NameEn == $"Once {seed.Tag}"));
    }

    [Theory]
    [InlineData(CatalogDuplicateStrategy.Update)]
    [InlineData(CatalogDuplicateStrategy.Skip)]
    [InlineData(CatalogDuplicateStrategy.Rename)]
    public async Task TheCountsShown_AreTheCountsDone(CatalogDuplicateStrategy strategy)
    {
        var seed = await SeedAsync();
        var outcome = await harness.ImportAsync(
            CatalogImportHarness.ProductSheet(
                Row(("SKU", seed.ParentSku), ("NameEN", $"Changed {seed.Tag}"), ("RecordType", "Parent"), ("PrimaryCategory", seed.CategorySlug)),
                Row(("SKU", $"ADD-{seed.Tag}"), ("NameEN", $"Added {seed.Tag}"), ("RecordType", "Parent"), ("PrimaryCategory", seed.CategorySlug))),
            strategy: strategy);

        outcome.AssertCompleted();
        Assert.Equal(outcome.Report.Rows.Count(r => r.Status == CatalogImportRowStatus.New), outcome.Summary!.CreatedCount);
        Assert.Equal(outcome.Report.Rows.Count(r => r.Status == CatalogImportRowStatus.Updated), outcome.Summary.UpdatedCount);
        Assert.Equal(
            outcome.Report.Rows.Count(r => r.Status is CatalogImportRowStatus.Skip or CatalogImportRowStatus.Duplicate), outcome.Summary.SkippedCount);
        await using var db = harness.NewContext();
        Assert.Equal(strategy == CatalogDuplicateStrategy.Update ? $"Changed {seed.Tag}" : $"Game {seed.Tag}", (await db.Products.SingleAsync(p => p.Id == seed.ProductId)).NameEn);
    }

    // ---------- status ----------

    [Fact]
    public async Task ANewProductAskingToBeActive_IsCreatedAsDraft()
    {
        var seed = await SeedAsync();
        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", $"D-{seed.Tag}"), ("NameEN", $"Draft {seed.Tag}"), ("RecordType", "Parent"), ("PrimaryCategory", seed.CategorySlug), ("Status", "Active"))));

        outcome.AssertCompleted();
        Assert.Contains(outcome.Report.Warnings, w => w.Contains("created as Draft"));
        await using var db = harness.NewContext();
        Assert.Equal(ProductStatus.Draft, (await db.Products.SingleAsync(p => p.ParentSku == $"D-{seed.Tag}")).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AProductGoesLive_OnlyWithAnActivePricedVariant(bool withVariant)
    {
        var seed = await SeedAsync();
        await using (var db = harness.NewContext())
        {
            (await db.Products.SingleAsync(p => p.Id == seed.ProductId)).Deactivate();
            (await db.ProductVariants.Where(v => v.ProductId == seed.ProductId).ToListAsync()).ForEach(v => v.Deactivate());
            await db.SaveChangesAsync();
        }

        var rows = new List<Dictionary<string, string>> { Row(("SKU", seed.ParentSku), ("RecordType", "Parent"), ("Status", "Active")) };
        if (withVariant)
        {
            rows.Add(Row(("SKU", seed.VariantSkus[0]), ("RecordType", "Variant"), ("Status", "Active")));
        }

        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet([.. rows]));

        await using var check = harness.NewContext();
        var status = (await check.Products.SingleAsync(p => p.Id == seed.ProductId)).Status;
        if (withVariant)
        {
            outcome.AssertCompleted();
            Assert.Equal(ProductStatus.Active, status);
            Assert.Equal(ProductVariantStatus.Inactive, (await check.ProductVariants.SingleAsync(v => v.Id == seed.VariantIds[1])).Status);
        }
        else
        {
            Assert.Contains("can't be made Active", outcome.Describe());
            Assert.Equal(ProductStatus.Inactive, status);
        }
    }

    // ---------- options ----------

    [Fact]
    public async Task TwoVariantsMaySwapOptions_ButNotShareThem()
    {
        var seed = await SeedAsync();
        Dictionary<string, string> Variant(int i, string value) => Row(("SKU", seed.VariantSkus[i]), ("RecordType", "Variant"), ("VariantOptions", $"Duration={value}"));

        var shared = await harness.ImportAsync(CatalogImportHarness.ProductSheet(Variant(0, "3 Months")));
        Assert.Contains("Duplicate variant combination", shared.Describe());

        (await harness.ImportAsync(CatalogImportHarness.ProductSheet(Variant(0, "3 Months"), Variant(1, "1 Month")))).AssertCompleted();
        await using var db = harness.NewContext();
        var link = (await db.ProductVariants.Include(v => v.SelectedOptions).SingleAsync(v => v.Id == seed.VariantIds[0])).SelectedOptions.Single();
        Assert.Equal("3 months", (await db.ProductOptions.SingleAsync(o => o.Id == link.OptionId)).Value, ignoreCase: true);
    }

    [Fact]
    public async Task TheSpecsRegionExample_LeavesOnlyDurationOnTheNewParent()
    {
        var seed = await SeedAsync();
        string p1 = $"GP-{seed.Tag}", p2 = $"GP-IN-{seed.Tag}", m1 = $"GP-IN-1M-{seed.Tag}", m3 = $"GP-IN-3M-{seed.Tag}";
        (await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", p1), ("NameEN", $"GP {seed.Tag}"), ("RecordType", "Parent"), ("VariantGroups", "Region, Duration"), ("PrimaryCategory", seed.CategorySlug)),
            Row(("SKU", m1), ("RecordType", "Variant"), ("ParentSKU", p1), ("VariantOptions", "Region=India; Duration=1 Month")),
            Row(("SKU", m3), ("RecordType", "Variant"), ("ParentSKU", p1), ("VariantOptions", "Region=India; Duration=3 Months"))))).AssertCompleted();
        Guid id;
        await using (var db = harness.NewContext())
        {
            id = (await db.ProductVariants.SingleAsync(v => v.Sku == m1)).Id;
        }

        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", p2), ("NameEN", $"GP India {seed.Tag}"), ("RecordType", "Parent"), ("VariantGroups", "Duration"), ("PrimaryCategory", seed.CategorySlug)),
            Row(("SKU", m1), ("RecordType", "Variant"), ("ParentSKU", p2), ("VariantOptions", "Duration=1 Month"), ("Operation", "Move"), ("ReplaceOptions", "Yes")),
            Row(("SKU", m3), ("RecordType", "Variant"), ("ParentSKU", p2), ("VariantOptions", "Duration=3 Months"), ("Operation", "Move"), ("ReplaceOptions", "Yes"))));

        outcome.AssertCompleted();
        await using var check = harness.NewContext();
        var target = await check.Products.SingleAsync(p => p.ParentSku == p2);
        var moved = await check.ProductVariants.Include(v => v.SelectedOptions).Where(v => v.ProductId == target.Id).ToListAsync();
        Assert.Equal([m1, m3], moved.Select(v => v.Sku).Order());
        Assert.Contains(moved, v => v.Id == id);
        Assert.All(moved, v => Assert.Single(v.SelectedOptions));
        Assert.Equal("duration", (await check.ProductOptionGroups.SingleAsync(g => g.ProductId == target.Id)).Key, ignoreCase: true);
        Assert.True(await check.Products.AnyAsync(p => p.ParentSku == p1)); // the emptied parent stays
    }

    [Fact]
    public async Task ListingTheVariantGroupsInAnotherOrder_ReordersThem_AndChangesNothingElse()
    {
        var seed = await SeedAsync();
        var sku = $"O-{seed.Tag}";
        (await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", sku), ("NameEN", $"Order {seed.Tag}"), ("RecordType", "Parent"), ("VariantGroups", "Region, Duration"), ("PrimaryCategory", seed.CategorySlug)),
            Row(("SKU", $"{sku}-1"), ("RecordType", "Variant"), ("ParentSKU", sku), ("VariantOptions", "Region=India; Duration=1 Month"))))).AssertCompleted();

        async Task<List<(Guid Id, string Key, string Name, bool Required)>> GroupsAsync()
        {
            await using var db = harness.NewContext();
            var product = (await db.Products.SingleAsync(p => p.ParentSku == sku)).Id;
            return (await db.ProductOptionGroups.Where(g => g.ProductId == product).OrderBy(g => g.SortOrder).ToListAsync())
                .Select(g => (g.Id, g.Key, g.DisplayName, g.IsRequired)).ToList();
        }

        await using (var db = harness.NewContext())
        {
            var region = await db.ProductOptionGroups.SingleAsync(g => g.Key == "region" && db.Products.Any(p => p.Id == g.ProductId && p.ParentSku == sku));
            region.Update("Country of the code", region.SortOrder, false, null, "بلد الكود");
            await db.SaveChangesAsync();
        }

        var before = await GroupsAsync();
        Assert.Equal(["region", "duration"], before.Select(g => g.Key));
        var sheet = CatalogImportHarness.ProductSheet(Row(("SKU", sku), ("RecordType", "Parent"), ("VariantGroups", "Duration, Region")));
        (await harness.ImportAsync(sheet)).AssertCompleted();

        Assert.Equal([before[1], before[0]], await GroupsAsync());

        var again = await harness.ImportAsync(sheet);
        again.AssertCompleted();
        Assert.Equal((0, 0), (again.Summary!.CreatedCount, again.Summary.UpdatedCount));

        // Naming only some of the groups says nothing about the others.
        var one = await harness.ImportAsync(CatalogImportHarness.ProductSheet(Row(("SKU", sku), ("RecordType", "Parent"), ("VariantGroups", "Region"))));
        one.AssertCompleted();
        Assert.Equal(0, one.Summary!.UpdatedCount);
    }

    [Fact]
    public async Task AConditionalGroup_IsCreatedUnderItsOption_AndSurvivesARoundTrip()
    {
        var seed = await SeedAsync();
        var sku = $"C-{seed.Tag}";
        (await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", sku), ("NameEN", $"Cond {seed.Tag}"), ("RecordType", "Parent"), ("VariantGroups", "Type, Region"), ("PrimaryCategory", seed.CategorySlug),
                ("GroupRules", "Region:Region:Optional:Type=Key")),
            Row(("SKU", $"{sku}-1"), ("RecordType", "Variant"), ("ParentSKU", sku), ("VariantOptions", "Type=Key; Region=India")),
            Row(("SKU", $"{sku}-2"), ("RecordType", "Variant"), ("ParentSKU", sku), ("VariantOptions", "Type=Account"))))).AssertCompleted();

        Guid product;
        await using (var db = harness.NewContext())
        {
            product = (await db.Products.SingleAsync(p => p.ParentSku == sku)).Id;
            var region = await db.ProductOptionGroups.SingleAsync(g => g.ProductId == product && g.ParentOptionId != null);
            Assert.Equal("key", (await db.ProductOptions.SingleAsync(o => o.Id == region.ParentOptionId)).Value, ignoreCase: true);
        }

        var again = await harness.ImportAsync(await harness.ExportAsync(product));
        again.AssertCompleted();
        Assert.Equal((0, 0), (again.Summary!.CreatedCount, again.Summary.UpdatedCount));
    }

    // ---------- clearing, categories and internal categories ----------

    [Fact]
    public async Task ClearFields_EmptiesOnlyWhatItNames()
    {
        var seed = await SeedAsync();
        (await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", seed.ParentSku), ("RecordType", "Parent"), ("ClearFields", "AdditionalDescription; AdditionalCategories"))))).AssertCompleted();

        await using var db = harness.NewContext();
        var product = await db.Products.Include(p => p.AdditionalCategories).Include(p => p.Collections).SingleAsync(p => p.Id == seed.ProductId);
        Assert.Null(product.AdditionalDescriptionEn);
        Assert.Empty(product.AdditionalCategories);
        Assert.Single(product.Collections);
        Assert.Equal("Description", product.DescriptionEn);
        Assert.Equal(77, product.StockQuantity);
    }

    [Fact]
    public async Task ACategorySheet_KeepsBlankCells_AppliesOrder_AndRefusesALoop()
    {
        var seed = await SeedAsync();
        var outcome = await harness.ImportAsync(
            CatalogImportHarness.Sheet("Categories", Row(("CategoryKey", seed.SecondSlug), ("NameEN", ""), ("NameAR", ""), ("ParentCategoryKey", seed.CategorySlug), ("SortOrder", "42"), ("Status", ""))),
            CatalogImportEntityType.Categories);
        outcome.AssertCompleted();
        await using (var db = harness.NewContext())
        {
            var second = await db.Categories.SingleAsync(c => c.Slug == seed.SecondSlug);
            Assert.Equal(($"Second {seed.Tag}", "ثانية", 42, true), (second.NameEn, second.NameAr, second.SortOrder, second.IsActive));
            Assert.Equal((await db.Categories.SingleAsync(c => c.Slug == seed.CategorySlug)).Id, second.ParentId);
        }

        var loop = await harness.ImportAsync(
            CatalogImportHarness.Sheet("Categories", Row(("CategoryKey", seed.CategorySlug), ("ParentCategoryKey", seed.SecondSlug))),
            CatalogImportEntityType.Categories);
        Assert.Equal(CatalogPackageJobStatus.Failed, loop.Status);
        Assert.Contains("loop", loop.Describe());
    }

    [Fact]
    public async Task AnInternalCategorySheet_KeepsColorAndIcon_WhenBlank()
    {
        var name = $"IC {Guid.NewGuid():N}"[..20];
        await using (var db = harness.NewContext())
        {
            db.ProductCollections.Add(ProductCollection.Create(name, "about", "blue", "pi-star", null, 999));
            await db.SaveChangesAsync();
        }

        var outcome = await harness.ImportAsync(
            CatalogImportHarness.Sheet("Collections", Row(("Name", name), ("Description", "new text"), ("Color", ""), ("Icon", ""), ("SortOrder", ""))),
            CatalogImportEntityType.Collections);

        outcome.AssertCompleted();
        await using var check = harness.NewContext();
        var saved = await check.ProductCollections.SingleAsync(c => c.Name == name);
        Assert.Equal(("new text", "blue", "pi-star", 999), (saved.Description, saved.Color, saved.Icon, saved.SortOrder));
    }

    // ---------- "Map to existing" for every field that offers it ----------

    [Fact]
    public async Task MappingAProductSku_MovesItsVariantRowsWithIt()
    {
        var seed = await SeedAsync();
        var wrong = $"OOPS-{seed.Tag}";
        var outcome = await harness.ImportAsync(
            CatalogImportHarness.ProductSheet(
                Row(("SKU", wrong), ("RecordType", "Parent"), ("NameEN", $"Mapped {seed.Tag}")),
                Row(("SKU", seed.VariantSkus[0]), ("RecordType", "Variant"), ("ParentSKU", wrong), ("SortOrder", "8"))),
            corrections: [new("Product", "SKU", wrong, seed.ParentSku, false)]);

        outcome.AssertCompleted();
        await using var db = harness.NewContext();
        Assert.Equal($"Mapped {seed.Tag}", (await db.Products.SingleAsync(p => p.Id == seed.ProductId)).NameEn);
        Assert.Equal((seed.ProductId, 8), ((await db.ProductVariants.SingleAsync(v => v.Id == seed.VariantIds[0])).ProductId, (await db.ProductVariants.SingleAsync(v => v.Id == seed.VariantIds[0])).SortOrder));
    }

    // ---------- size ----------

    [Fact]
    public async Task TenThousandRows_ImportAndReimport()
    {
        var seed = await SeedAsync();
        var rows = new List<Dictionary<string, string>>();
        for (var p = 0; p < 2000; p++)
        {
            var sku = $"BIG{p}-{seed.Tag}";
            rows.Add(Row(("SKU", sku), ("NameEN", $"Big {p} {seed.Tag}"), ("RecordType", "Parent"), ("ParentSKU", ""), ("VariantGroups", "Duration"),
                ("PrimaryCategory", seed.CategorySlug), ("AdditionalCategories", seed.SecondSlug), ("VariantOptions", "")));
            for (var v = 1; v <= 4; v++)
            {
                rows.Add(Row(("SKU", $"{sku}-{v}"), ("NameEN", ""), ("RecordType", "Variant"), ("ParentSKU", sku), ("VariantGroups", ""),
                    ("PrimaryCategory", ""), ("AdditionalCategories", ""), ("VariantOptions", $"Duration={v} Month")));
            }
        }

        var file = CatalogImportHarness.ProductSheet([.. rows]);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var first = await harness.ImportAsync(file);
        var firstTime = clock.Elapsed;
        first.AssertCompleted();
        clock.Restart();
        var second = await harness.ImportAsync(file);
        var secondTime = clock.Elapsed;

        second.AssertCompleted();
        Assert.Equal((0, 0), (second.Summary!.CreatedCount, second.Summary.UpdatedCount));

        for (var i = 0; i < rows.Count; i++)
        {
            rows[i]["SortOrder"] = (i % 50 + 1).ToString();
        }

        clock.Restart();
        var third = await harness.ImportAsync(CatalogImportHarness.ProductSheet([.. rows]));
        third.AssertCompleted();
        Assert.Equal(10_000, third.Summary!.UpdatedCount);
        output.WriteLine($"10,000 rows updated: {clock.Elapsed.TotalSeconds:0.0}s");
        output.WriteLine($"10,000 rows: first {firstTime.TotalSeconds:0.0}s, unchanged again {secondTime.TotalSeconds:0.0}s");
        Assert.True(firstTime < TimeSpan.FromMinutes(3) && secondTime < TimeSpan.FromMinutes(1), $"{firstTime} / {secondTime}");
    }

    // ---------- "Generate new" and "Skip" follow the rules of what they really do ----------

    [Fact]
    public async Task ACopyOfAnActiveProduct_StartsAsDraft()
    {
        var seed = await SeedAsync();
        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", seed.ParentSku), ("NameEN", $"Copy {seed.Tag}"), ("RecordType", "Parent"), ("PrimaryCategory", ""), ("Status", "Active"))),
            strategy: CatalogDuplicateStrategy.Rename);

        outcome.AssertCompleted();
        await using var db = harness.NewContext();
        Assert.Equal(ProductStatus.Draft, (await db.Products.SingleAsync(p => p.NameEn == $"Copy {seed.Tag}")).Status);
        Assert.Equal(ProductStatus.Active, (await db.Products.SingleAsync(p => p.Id == seed.ProductId)).Status);
    }

    [Fact]
    public async Task ACopyWithoutAName_IsRefused()
    {
        var seed = await SeedAsync();
        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", seed.ParentSku), ("RecordType", "Parent"), ("PrimaryCategory", seed.CategorySlug), ("SortOrder", "4"))),
            strategy: CatalogDuplicateStrategy.Rename);

        Assert.Equal(CatalogPackageJobStatus.Failed, outcome.Status);
        Assert.Contains("NameEn is required", outcome.Describe());
    }

    [Fact]
    public async Task ACopyOfAVariant_MayNotRepeatItsOptionsUnderTheSameParent()
    {
        var seed = await SeedAsync();
        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", seed.VariantSkus[0]), ("RecordType", "Variant"), ("ParentSKU", seed.ParentSku), ("VariantOptions", "Duration=1 Month"))),
            strategy: CatalogDuplicateStrategy.Rename);

        Assert.Contains("Duplicate variant combination", outcome.Describe());
        // The row still offers its own choice, so the admin can go back to updating it.
        Assert.Contains(outcome.Report.Rows.Single(r => r.EntityType == "Variant").FieldIssues, i => i.IssueType == "DuplicateSku");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASkippedVariant_DoesNotCountTowardsMakingItsProductActive(bool byOperation)
    {
        var seed = await SeedAsync();
        await using (var db = harness.NewContext())
        {
            (await db.Products.SingleAsync(p => p.Id == seed.ProductId)).Deactivate();
            (await db.ProductVariants.Where(v => v.ProductId == seed.ProductId).ToListAsync()).ForEach(v => v.Deactivate());
            await db.SaveChangesAsync();
        }

        var outcome = await harness.ImportAsync(
            CatalogImportHarness.ProductSheet(
                Row(("SKU", seed.ParentSku), ("RecordType", "Parent"), ("Status", "Active"), ("Operation", "")),
                Row(("SKU", seed.VariantSkus[0]), ("RecordType", "Variant"), ("Status", "Active"), ("Operation", byOperation ? "Skip" : ""))),
            rowOverrides: byOperation ? null : [new(3, "Variant", CatalogDuplicateStrategy.Skip)]);

        Assert.Contains("can't be made Active", outcome.Describe());
    }

    [Fact]
    public async Task Skipping_LeavesOptionsUntouchedToo()
    {
        var seed = await SeedAsync();
        var before = await SnapshotAsync(seed);
        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", seed.VariantSkus[0]), ("RecordType", "Variant"), ("ParentSKU", seed.ParentSku), ("VariantOptions", "Duration=9 Months; Region=India"))),
            strategy: CatalogDuplicateStrategy.Skip);

        outcome.AssertCompleted();
        Assert.Equal((0, 0), (outcome.Summary!.CreatedCount, outcome.Summary.UpdatedCount));
        Assert.Equal(before, await SnapshotAsync(seed));
    }

    [Fact]
    public async Task AProductWithoutASku_IsNeverMatchedByItsNameAlone()
    {
        var seed = await SeedAsync();
        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", ""), ("NameEN", $"Game {seed.Tag}"), ("RecordType", "Parent"), ("SortOrder", "9"))));

        Assert.Equal(CatalogPackageJobStatus.Failed, outcome.Status);
        Assert.Contains(seed.ParentSku, outcome.Describe());
    }

    [Fact]
    public async Task AnOptionOfAConditionalGroup_NeedsTheOptionThatRevealsIt()
    {
        var seed = await SeedAsync();
        var sku = $"R-{seed.Tag}";
        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", sku), ("NameEN", $"Rev {seed.Tag}"), ("RecordType", "Parent"), ("VariantGroups", "Type, Region"), ("PrimaryCategory", seed.CategorySlug),
                ("GroupRules", "Region:Region:Optional:Type=Key")),
            Row(("SKU", $"{sku}-1"), ("RecordType", "Variant"), ("ParentSKU", sku), ("VariantOptions", "Type=Key; Region=India")),
            Row(("SKU", $"{sku}-2"), ("RecordType", "Variant"), ("ParentSKU", sku), ("VariantOptions", "Type=Account; Region=India"))));

        Assert.Equal(CatalogPackageJobStatus.Failed, outcome.Status);
        Assert.Contains("Type=Key", string.Join(' ', outcome.Report.Rows.Single(r => r.EntityType == "Variant" && r.Status == CatalogImportRowStatus.Invalid).Errors), StringComparison.OrdinalIgnoreCase);
    }

    // ---------- a move takes everything that hangs on the variant with it ----------

    [Fact]
    public async Task MovingAVariant_KeepsItsCodesAndPrices_AndMovesItsSupplierLinkInstructionsAndCarts()
    {
        var seed = await SeedAsync();
        var target = await SeedAsync();
        var variantId = seed.VariantIds[0];
        Guid codeId, instructionsId;
        await using (var db = harness.NewContext())
        {
            var batch = InventoryBatch.Create(variantId, "Batch");
            var code = DigitalInventoryCode.Create(variantId, batch.Id, $"CODE-{seed.Tag}");
            var instructions = HAMBOX.Modules.Catalog.Domain.Instructions.ProductInstructions.CreateDraft(seed.ProductId, variantId, "How", "<p>steps</p>");
            db.AddRange(batch, code, instructions);
            await db.SaveChangesAsync();
            (codeId, instructionsId) = (code.Id, instructions.Id);
        }

        var mapping = SupplierProductMapping.Create(Guid.NewGuid(), seed.ProductId, $"EXT-{seed.Tag}", null, null, 5m, "USD", 1, variantId);
        await using (var suppliers = harness.NewSuppliers())
        {
            suppliers.SupplierProductMappings.Add(mapping);
            await suppliers.SaveChangesAsync();
        }

        var outcome = await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", seed.VariantSkus[0]), ("RecordType", "Variant"), ("ParentSKU", target.ParentSku), ("VariantOptions", "Duration=12 Months"), ("Operation", "Move"))));

        outcome.AssertCompleted();
        await using (var suppliers = harness.NewSuppliers())
        {
            Assert.Equal(target.ProductId, (await suppliers.SupplierProductMappings.SingleAsync(m => m.Id == mapping.Id)).InternalProductId);
        }

        await using var check = harness.NewContext();
        var moved = await check.ProductVariants.SingleAsync(v => v.Id == variantId);
        Assert.Equal((target.ProductId, (decimal?)10m, (decimal?)50m), (moved.ProductId, moved.PriceOverride, moved.ComparePrice));
        Assert.Equal(variantId, (await check.DigitalInventoryCodes.SingleAsync(c => c.Id == codeId)).VariantId);
        Assert.Equal(target.ProductId, (await check.ProductInstructions.SingleAsync(i => i.Id == instructionsId)).ProductId);
        Assert.Contains((variantId, target.ProductId), harness.Relocator.Moved);
        Assert.True(await check.InventoryAuditLogs.AnyAsync(l => l.VariantId == variantId && l.ProductId == target.ProductId));
    }
    /// <summary>The same promise the dashboard's move makes: a product that a sheet leaves empty leads to where its variants went.</summary>
    [Fact]
    public async Task MovingEveryVariantAway_LeadsOldLinksToTheNewProduct_OnlyWhenThereIsOne()
    {
        var seed = await SeedAsync();
        var target = await SeedAsync();
        Dictionary<string, string> Move(int index, string parent, string duration) => Row(
            ("SKU", seed.VariantSkus[index]), ("RecordType", "Variant"), ("ParentSKU", parent), ("VariantOptions", $"Duration={duration}"), ("Operation", "Move"));
        async Task<Guid?> LeadsToAsync(Guid product)
        {
            await using var db = harness.NewContext();
            return (await db.Products.SingleAsync(p => p.Id == product)).MovedToProductId;
        }

        (await harness.ImportAsync(CatalogImportHarness.ProductSheet(Move(0, target.ParentSku, "24 Months")))).AssertCompleted();
        if (seed.VariantIds.Length > 1)
        {
            Assert.Null(await LeadsToAsync(seed.ProductId)); // it still sells the others
            (await harness.ImportAsync(CatalogImportHarness.ProductSheet(
                Enumerable.Range(1, seed.VariantIds.Length - 1).Select(i => Move(i, target.ParentSku, $"{30 + i} Months")).ToArray()))).AssertCompleted();
        }

        Assert.Equal(target.ProductId, await LeadsToAsync(seed.ProductId));

        // One comes home: the product sells again, so its own link is its own.
        (await harness.ImportAsync(CatalogImportHarness.ProductSheet(Move(0, seed.ParentSku, "24 Months")))).AssertCompleted();
        Assert.Null(await LeadsToAsync(seed.ProductId));
    }
}
