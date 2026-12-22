using System.Diagnostics;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.Categories.DeleteCategory;
using HAMBOX.Modules.Catalog.Application.Features.Filters;
using HAMBOX.Modules.Catalog.Application.Features.History;
using HAMBOX.Modules.Catalog.Application.Features.Inventory;
using HAMBOX.Modules.Catalog.Application.Features.Products.BulkProducts;
using HAMBOX.Modules.Catalog.Application.Features.Products.DeleteProduct;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Collections;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.History;
using HAMBOX.Modules.Catalog.Domain.Instructions;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Catalog.Infrastructure.History;
using HAMBOX.Modules.Catalog.Infrastructure.Persistence;
using HAMBOX.Modules.Suppliers.Domain.Suppliers;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace HAMBOX.IntegrationTests.Catalog;

/// <summary>Change history and restore, on SQL Server with the running site's own save pipeline.</summary>
public sealed class CatalogHistoryTests(CatalogImportHarness harness, ITestOutputHelper output) : IClassFixture<CatalogImportHarness>
{
    private sealed record Seeded(string Tag, Guid ProductId, string ParentSku, Guid VariantId, string VariantSku, Guid CategoryId, string Slug);

    private static Dictionary<string, string> Row(params (string Header, string Value)[] cells) => cells.ToDictionary(c => c.Header, c => c.Value);

    private async Task<Seeded> SeedAsync()
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = harness.NewContext();
        var category = Category.Create("فئة", $"Cat {tag}", $"cat-{tag.ToLowerInvariant()}");
        var collection = ProductCollection.Create($"Internal {tag}");
        var product = Product.Create("اسم", $"Game {tag}", "وصف", "Description", 12.5m, category.Id);
        product.SetParentSku($"PAR-{tag}");
        product.SetCollections([collection.Id]);
        product.Activate();
        var group = ProductOptionGroup.Create(product.Id, "Duration", "Duration");
        var option = ProductOption.Create(group.Id, "1 Month", "1 Month");
        var variant = ProductVariant.Create(product.Id, $"V1-{tag}", priceOverride: 10m, comparePrice: 50m);
        variant.SetOptions([option.Id]);
        variant.Activate();
        db.AddRange(category, collection, product, group, option, variant);
        await db.SaveChangesAsync();
        return new(tag, product.Id, $"PAR-{tag}", variant.Id, variant.Sku, category.Id, category.Slug);
    }

    /// <summary>Every covered record of the whole catalog as the history itself would describe it.</summary>
    private async Task<string> StateAsync()
    {
        await using var db = harness.NewContext();
        await using var suppliers = harness.NewSuppliers();
        var lines = new List<string>();
        foreach (var type in CatalogHistoryModel.Types.Values)
        {
            DbContext context = type == typeof(SupplierProductMapping) ? suppliers : db;
            var rows = (IQueryable<object>)typeof(DbContext).GetMethod(nameof(DbContext.Set), [])!.MakeGenericMethod(type).Invoke(context, null)!;
            foreach (var row in await rows.ToListAsync())
            {
                var entry = context.Entry(row);
                lines.Add($"{type.Name} " + string.Join('|', CatalogHistoryModel.Properties(entry.Metadata)
                    .Where(p => !CatalogHistoryModel.Stamps.Contains(p.Name))
                    .Select(p => CatalogHistoryModel.ToJson(p, entry.Property(p.Name).CurrentValue)?.ToJsonString())));
            }
        }

        lines.Sort(StringComparer.Ordinal);
        return string.Join('\n', lines);
    }

    private async Task<CatalogOperation> LastAsync()
    {
        await using var db = harness.NewContext();
        return await db.CatalogOperations.OrderByDescending(o => o.OccurredOnUtc).FirstAsync();
    }

    private async Task<CatalogOperation> DoAsync(string name, Func<CatalogDbContext, Task> work)
    {
        var operation = new CatalogOperationContext { Name = name };
        await using var db = harness.NewContext(operation);
        await work(db);
        await db.SaveChangesAsync();
        return operation.Header!;
    }

    private async Task<(int Operations, int Changes)> CountAsync()
    {
        await using var db = harness.NewContext();
        return (await db.CatalogOperations.CountAsync(), await db.CatalogChanges.CountAsync());
    }

    private Task<CatalogOperation> EditAsync(Seeded seed, Action<Product, ProductVariant> edit, string name = "UpdateProduct") => DoAsync(name, async db =>
        edit(await db.Products.SingleAsync(p => p.Id == seed.ProductId), await db.ProductVariants.SingleAsync(v => v.Id == seed.VariantId)));

    // ---------- recording ----------

    [Fact]
    public async Task AnEdit_RecordsWhoWhatAndOnlyTheFieldsThatChanged()
    {
        var seed = await SeedAsync();
        var operation = await EditAsync(seed, (_, v) => v.SetPriceOverride(11.5m));

        await using var db = harness.NewContext();
        var change = await db.CatalogChanges.SingleAsync(c => c.OperationId == operation.Id);
        Assert.Equal(("UpdateProduct", CatalogOperationSource.Manual, "admin-1", "Test Admin"), (operation.Name, operation.Source, operation.UserId, operation.UserName));
        Assert.Equal(("ProductVariant", CatalogChangeKind.Updated, seed.ProductId, $"Game {seed.Tag}", seed.VariantSku), (change.EntityType, change.Kind, change.RootId, change.RootLabel, change.Label));
        Assert.Equal("{\"PriceOverride\":10.00}", change.BeforeJson);
        Assert.Equal("{\"PriceOverride\":11.50}", change.AfterJson);
    }

    [Fact]
    public async Task SellingACode_LeavesNoHistory()
    {
        var seed = await SeedAsync();
        await using (var db = harness.NewContext())
        {
            var batch = InventoryBatch.Create(seed.VariantId, "Batch");
            db.AddRange(batch, DigitalInventoryCode.Create(seed.VariantId, batch.Id, $"SECRET-{seed.Tag}"));
            await db.SaveChangesAsync();
        }

        await using (var db = harness.NewContext())
        {
            var code = await db.DigitalInventoryCodes.SingleAsync(c => c.VariantId == seed.VariantId);
            code.Reserve();
            await db.SaveChangesAsync();
            code.MarkSold(Guid.NewGuid(), Guid.NewGuid());
            var product = await db.Products.SingleAsync(p => p.Id == seed.ProductId);
            product.SetInitialStock(5);
            product.ReserveStock(1);
            await db.SaveChangesAsync();
        }

        await using var check = harness.NewContext();
        Assert.Equal(1, await check.CatalogOperations.CountAsync(o => check.CatalogChanges.Any(c => c.OperationId == o.Id && c.RootId == seed.ProductId)));
        Assert.False(await check.CatalogChanges.AnyAsync(c => (c.AfterJson ?? "").Contains($"SECRET-{seed.Tag}")));
    }

    [Fact]
    public async Task EveryTableIsEitherInTheHistoryOrLeftOutOnPurpose()
    {
        string[] leftOut =
        [
            nameof(DigitalInventoryCode), nameof(DeletedInventoryCode), nameof(InventoryBatch), nameof(InventoryReservation), nameof(InventoryAuditLog),
            nameof(InventorySupplier), "ProductDraft", "SearchQueryLog", "ProductViewEvent", "CatalogPackageJob", nameof(FilterImportLog), nameof(FilterListHistory),
            nameof(CatalogOperation), nameof(CatalogChange), nameof(CatalogRestoreRun), "CatalogBulkEditRun",
        ];
        await using var db = harness.NewContext();
        Assert.Empty(db.Model.GetEntityTypes().Select(t => t.ClrType.Name).Except(leftOut).Except(CatalogHistoryModel.Types.Keys));
    }

    [Fact]
    public async Task AnUnchangedOrFailedImport_LeavesNoHistory()
    {
        var seed = await SeedAsync();
        var sheet = CatalogImportHarness.ProductSheet(Row(("SKU", seed.ParentSku), ("RecordType", "Parent"), ("SortOrder", "4")));
        (await harness.ImportAsync(sheet)).AssertCompleted();
        var before = await CountAsync();

        (await harness.ImportAsync(sheet)).AssertCompleted();
        await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", seed.ParentSku), ("RecordType", "Parent"), ("SortOrder", "9")),
            Row(("SKU", $"BAD-{seed.Tag}"), ("RecordType", "Variant"), ("SortOrder", "1"))));

        Assert.Equal(before, await CountAsync());
    }

    [Fact]
    public async Task TheList_ShowsNamesForIds_AndHidesCostsFromThoseWhoMayNotSeeThem()
    {
        var a = await SeedAsync();
        var b = await SeedAsync();
        var edit = await EditAsync(a, (p, v) => { p.ChangeCategory(b.CategoryId); v.SetCostPrice(4m); });
        await harness.RestoreAsync(new(edit.Id));

        await using var db = harness.NewContext();
        var list = await CatalogImportHarness.Reader(db, true).ListAsync(new(null, $"Game {a.Tag}", null, null, null, null, 1, 10), null, CancellationToken.None);
        var listed = list.Items.Single(o => o.Id == edit.Id);
        Assert.Equal((2, 1, true), (listed.UpdatedCount, listed.RecordCount, listed.WasRestored));
        Assert.Equal(edit.Id, list.Items.First().RestoredOperationId);

        var open = (await CatalogImportHarness.Reader(db, true).ChangesAsync(edit.Id, null, 1, 50, CancellationToken.None)).Items.SelectMany(c => c.Fields).ToList();
        Assert.Contains(new CatalogChangeFieldDto("CategoryId", $"Cat {a.Tag}", $"Cat {b.Tag}"), open);
        Assert.Contains(new CatalogChangeFieldDto("CostPrice", null, "4.00"), open);
        var closed = (await CatalogImportHarness.Reader(db, false).ChangesAsync(edit.Id, null, 1, 50, CancellationToken.None)).Items.SelectMany(c => c.Fields);
        Assert.Contains(new CatalogChangeFieldDto("CostPrice", null, "•••"), closed);

        var deleted = await EditAsync(a, (_, v) => v.SoftDelete());
        var counts = (await CatalogImportHarness.Reader(db, true).ListAsync(new(null, null, null, null, null, null, 1, 1), deleted.Id, CancellationToken.None)).Items.Single();
        Assert.Equal((0, 1), (counts.UpdatedCount, counts.DeletedCount));
        Assert.Equal(CatalogChangeKind.Deleted, (await CatalogImportHarness.Reader(db, true).ChangesAsync(deleted.Id, null, 1, 5, CancellationToken.None)).Items.Single().Kind);
    }

    // ---------- restoring ----------

    [Fact]
    public async Task UndoingANewImport_RemovesIt_AndTheSameSheetCanBeImportedAgain_AndUndoingTheUndoBringsItBack()
    {
        var seed = await SeedAsync();
        var before = await StateAsync();
        var sku = $"NEW-{seed.Tag}";
        var sheet = CatalogImportHarness.ProductSheet(
            Row(("SKU", sku), ("NameEN", $"New {seed.Tag}"), ("RecordType", "Parent"), ("PrimaryCategory", seed.Slug), ("VariantGroups", "Region")),
            Row(("SKU", $"{sku}-1"), ("RecordType", "Variant"), ("ParentSKU", sku), ("VariantOptions", "Region=India"), ("NormalPrice", "5")),
            Row(("SKU", seed.VariantSku), ("RecordType", "Variant"), ("SortOrder", "7")));
        (await harness.ImportAsync(sheet)).AssertCompleted();
        var imported = await StateAsync();
        var import = await LastAsync();
        Assert.Equal((CatalogOperationSource.Import, "import.xlsx"), (import.Source, import.FileName));
        Assert.NotNull(import.PackageJobId);

        var plan = await harness.PreviewRestoreAsync(new(import.Id));
        Assert.Equal(0, plan.BlockedCount);
        var undo = await harness.RestoreAsync(new(import.Id), plan.Fingerprint);
        Assert.Equal(before, await StateAsync());

        await harness.RestoreAsync(new(undo.OperationId!.Value));
        Assert.Equal(imported, await StateAsync());

        await harness.RestoreAsync(new((await LastAsync()).Id));
        (await harness.ImportAsync(sheet)).AssertCompleted();
        await using var db = harness.NewContext();
        Assert.Equal(1, await db.Products.CountAsync(p => p.ParentSku == sku));
    }

    [Fact]
    public async Task ALaterEditOfTheSameField_Blocks_AndALaterEditOfAnotherFieldIsKept()
    {
        var seed = await SeedAsync();
        var priced = await EditAsync(seed, (_, v) => v.SetPriceOverride(20m));
        await EditAsync(seed, (_, v) => v.SetComparePrice(99m));
        await harness.RestoreAsync(new(priced.Id));
        await using (var db = harness.NewContext())
        {
            var v = await db.ProductVariants.SingleAsync(x => x.Id == seed.VariantId);
            Assert.Equal((10m, 99m), (v.PriceOverride, v.ComparePrice));
        }

        var second = await EditAsync(seed, (p, v) => { v.SetPriceOverride(21m); p.SetSortOrder(6); });
        await EditAsync(seed, (_, v) => v.SetPriceOverride(22m));
        var plan = await harness.PreviewRestoreAsync(new(second.Id));
        Assert.Contains("edited later (PriceOverride)", plan.Rows.Single(r => r.Action == CatalogRestoreAction.Blocked).Reason);
        await Assert.ThrowsAsync<CatalogRestoreBlockedException>(() => harness.RestoreAsync(new(second.Id)));

        var partly = await harness.RestoreAsync(new(second.Id, SkipBlocked: true));
        Assert.Equal((1, 1), (partly.Restored, partly.Skipped));
        await using var check = harness.NewContext();
        Assert.Equal(22m, (await check.ProductVariants.SingleAsync(x => x.Id == seed.VariantId)).PriceOverride);
        Assert.Equal(0, (await check.Products.SingleAsync(x => x.Id == seed.ProductId)).SortOrder);
    }

    /// <summary>Entries written before variants had details of their own know nothing about those fields.</summary>
    [Fact]
    public async Task AnEntryFromBeforeVariantsHadTheirOwnDetails_IsUndone_AndLeavesThoseDetailsAlone()
    {
        var seed = await SeedAsync();
        var sku = $"OLD-{seed.Tag}";
        var added = await DoAsync("CreateVariant", async db =>
        {
            db.Add(ProductVariant.Create(seed.ProductId, sku, priceOverride: 5m));
            (await db.ProductVariants.SingleAsync(v => v.Id == seed.VariantId)).SetPriceOverride(20m);
        });
        await using (var db = harness.NewContext())
        {
            string[] unknownThen =
            [
                "NameEn", "NameAr", "DescriptionEn", "DescriptionAr", "AdditionalDescriptionAr", "ImageUrl", "CategoryId", "HasOwnCategories", "HasOwnCollections",
                "HasOwnLimits", "MaxPerOrder", "MaxPerUserPerDay", "RequiresManualReview", "ExemptMembersFromLimits",
            ];
            var change = await db.CatalogChanges.SingleAsync(x => x.OperationId == added.Id && x.Label == sku);
            var after = System.Text.Json.Nodes.JsonNode.Parse(change.AfterJson!)!.AsObject();
            var known = after.Count;
            foreach (var name in unknownThen)
            {
                after.Remove(name);
            }

            Assert.True(after.Count < known);
            await db.Database.ExecuteSqlAsync($"UPDATE catalog.CatalogChanges SET AfterJson = {after.ToJsonString()} WHERE Id = {change.Id}");
        }

        await EditAsync(seed, (_, v) => v.SetNames("Own name", "اسم خاص"));
        Assert.Equal(0, (await harness.PreviewRestoreAsync(new(added.Id))).BlockedCount);
        await harness.RestoreAsync(new(added.Id));

        await using var check = harness.NewContext();
        var kept = await check.ProductVariants.SingleAsync(v => v.Id == seed.VariantId);
        Assert.Equal((10m, "Own name"), (kept.PriceOverride, kept.NameEn));
        Assert.False(await check.ProductVariants.AnyAsync(v => v.Sku == sku && !v.IsDeleted));
    }

    [Fact]
    public async Task ACatalogThatChangedAfterThePreview_IsNotRestored()
    {
        var seed = await SeedAsync();
        var edit = await EditAsync(seed, (p, v) => { v.SetPriceOverride(20m); p.SetSortOrder(3); });
        var plan = await harness.PreviewRestoreAsync(new(edit.Id));
        await EditAsync(seed, (p, _) => p.SetSortOrder(4));
        var error = await Assert.ThrowsAsync<CatalogRestoreBlockedException>(() => harness.RestoreAsync(new(edit.Id, SkipBlocked: true), plan.Fingerprint));
        Assert.Contains("changed after", error.Message);
    }

    [Fact]
    public async Task TheBackgroundRun_ReportsWhatItDid_OrWhyItDidNothing()
    {
        var seed = await SeedAsync();
        var edit = await EditAsync(seed, (_, v) => v.SetPriceOverride(20m));
        var refused = await harness.RunRestoreJobAsync(new(edit.Id), "SOMETHING-ELSE");
        Assert.Equal((CatalogRestoreStatus.Failed, (Guid?)null), (refused.Status, refused.ResultOperationId));
        Assert.Contains("changed after", refused.Error);

        var request = new CatalogRestoreRequest(edit.Id, CatalogRestoreScope.Operation, [$"Product:{seed.ProductId}"]);
        var done = await harness.RunRestoreJobAsync(request, (await harness.PreviewRestoreAsync(request)).Fingerprint);
        Assert.Equal((CatalogRestoreStatus.Completed, 1), (done.Status, done.RestoredCount));
        await using var db = harness.NewContext();
        var recorded = await db.CatalogOperations.SingleAsync(o => o.Id == done.ResultOperationId);
        Assert.Equal((CatalogOperationSource.Restore, edit.Id, "admin-1"), (recorded.Source, recorded.RestoredOperationId, recorded.UserId));
    }

    [Theory]
    [InlineData("order")]
    [InlineData("code")]
    [InlineData("later variant")]
    public async Task SomethingCreatedThatIsNowInUse_IsNotRemoved(string use)
    {
        var seed = await SeedAsync();
        await using var read = harness.NewContext();
        var created = await read.CatalogChanges.Where(c => c.EntityKey == seed.ProductId.ToString()).Select(c => c.OperationId).SingleAsync();
        if (use == "order")
        {
            harness.Ordered.Add(seed.VariantId);
        }
        else
        {
            await DoAsync("Use", db =>
            {
                var batch = InventoryBatch.Create(seed.VariantId, "Batch");
                object[] rows = use == "code"
                    ? [batch, DigitalInventoryCode.Create(seed.VariantId, batch.Id, $"C-{seed.Tag}")]
                    : [ProductVariant.Create(seed.ProductId, $"LATER-{seed.Tag}", priceOverride: 1m)];
                db.AddRange(rows);
                return Task.CompletedTask;
            });
        }

        var plan = await harness.PreviewRestoreAsync(new(created));
        Assert.Contains(plan.Rows, r => r.Action == CatalogRestoreAction.Blocked
            && r.Reason!.Contains(use switch { "order" => "ordered it", "code" => "stock codes", _ => "added to it later" }, StringComparison.Ordinal));
        await Assert.ThrowsAsync<CatalogRestoreBlockedException>(() => harness.RestoreAsync(new(created)));
        await harness.RestoreAsync(new(created, SkipBlocked: true));
        await using var check = harness.NewContext();
        Assert.True(await check.Products.AnyAsync(p => p.Id == seed.ProductId));
        Assert.Equal(1, await check.ProductVariantOptions.CountAsync(o => o.VariantId == seed.VariantId));
        Assert.Equal(1, await check.ProductOptions.CountAsync(o => check.ProductOptionGroups.Any(g => g.Id == o.OptionGroupId && g.ProductId == seed.ProductId)));
    }

    [Fact]
    public async Task ADeletedProduct_ComesBackWithItsImages()
    {
        var seed = await SeedAsync();
        await DoAsync("AddImage", async db =>
        {
            var product = await db.Products.Include(p => p.Images).SingleAsync(p => p.Id == seed.ProductId);
            db.ProductImages.Add(product.AddImage($"/{seed.Tag}.png", $"products/{seed.Tag}.png", $"{seed.Tag}.png", "image/png", 10, 0, true));
        });
        var before = await StateAsync();
        await using (var db = harness.NewContext())
        {
            Assert.True((await new DeleteProductCommandHandler(db).Handle(new DeleteProductCommand(seed.ProductId), CancellationToken.None)).IsSuccess);
        }

        Assert.NotEqual(before, await StateAsync());
        await harness.RestoreAsync(new((await LastAsync()).Id));
        Assert.Equal(before, await StateAsync());
    }

    [Fact]
    public async Task ABroughtBackSku_ThatSomeoneElseTook_IsBlocked()
    {
        var seed = await SeedAsync();
        var deleted = await EditAsync(seed, (_, v) => v.SoftDelete(), "DeleteVariant");
        await DoAsync("Create", db =>
        {
            db.ProductVariants.Add(ProductVariant.Create(seed.ProductId, seed.VariantSku, priceOverride: 3m));
            return Task.CompletedTask;
        });

        var plan = await harness.PreviewRestoreAsync(new(deleted.Id));
        Assert.Contains("Sku is now used", plan.Rows.Single().Reason);
    }

    [Fact]
    public async Task CategoriesFiltersAndTemplates_AreRestored()
    {
        var seed = await SeedAsync();
        Guid childId = Guid.Empty, filterId = Guid.Empty, templateId = Guid.Empty;
        await DoAsync("Setup", db =>
        {
            var child = Category.Create("ابن", $"Child {seed.Tag}", $"child-{seed.Tag.ToLowerInvariant()}");
            child.SetParent(seed.CategoryId);
            var filter = FilterDefinition.Create($"genre-{seed.Tag}", "Genre", null);
            var value = FilterValue.Create(filter.Id, "action", "Action", null, 0);
            var template = OptionGroupTemplate.Create($"Template {seed.Tag}");
            db.AddRange(child, filter, value, ProductFilterValue.Create(seed.ProductId, filter.Id, value.Id),
                CategoryFacetSetting.Create(seed.CategoryId, filter.Key, null, null, 0, true), template, OptionGroupTemplateOption.Create(template.Id, "a", "A"));
            (childId, filterId, templateId) = (child.Id, filter.Id, template.Id);
            return Task.CompletedTask;
        });
        var before = await StateAsync();

        await using (var db = harness.NewContext())
        {
            Assert.True((await new DeleteFilterDefinitionCommandHandler(db).Handle(new DeleteFilterDefinitionCommand(filterId), CancellationToken.None)).IsSuccess);
        }

        await harness.RestoreAsync(new((await LastAsync()).Id));
        Assert.Equal(before, await StateAsync());

        await using (var db = harness.NewContext())
        {
            Assert.True((await new DeleteOptionGroupTemplateCommandHandler(db).Handle(new DeleteOptionGroupTemplateCommand(templateId), CancellationToken.None)).IsSuccess);
        }

        await harness.RestoreAsync(new((await LastAsync()).Id));
        Assert.Equal(before, await StateAsync());

        await using (var db = harness.NewContext())
        {
            Assert.True((await new DeleteCategoryCommandHandler(db).Handle(new DeleteCategoryCommand(childId), CancellationToken.None)).IsSuccess);
        }

        var deletion = await LastAsync();
        await harness.RestoreAsync(new(deletion.Id));
        Assert.Equal(before, await StateAsync());

        // Its parent goes away later: the child can no longer be brought back on its own.
        var gone = await DoAsync("Delete", async db => db.Categories.Remove(await db.Categories.SingleAsync(c => c.Id == childId)));
        await DoAsync("DeleteParent", async db => db.Categories.Remove(await db.Categories.SingleAsync(c => c.Id == seed.CategoryId)));
        Assert.Contains("no longer exists", (await harness.PreviewRestoreAsync(new(gone.Id))).Rows.Single().Reason);
    }

    [Fact]
    public async Task UndoingAMove_TakesTheVariantHomeWithItsSupplierInstructionsAndCarts()
    {
        var from = await SeedAsync();
        var to = await SeedAsync();
        await DoAsync("Setup", db =>
        {
            db.Add(ProductInstructions.CreateDraft(from.ProductId, from.VariantId, "How", "<p>steps</p>"));
            return Task.CompletedTask;
        });
        await using (var suppliers = harness.NewSuppliers())
        {
            suppliers.SupplierProductMappings.AddRange(
                SupplierProductMapping.Create(Guid.NewGuid(), from.ProductId, "OWN", null, null, 5m, "USD", 1, from.VariantId),
                SupplierProductMapping.Create(Guid.NewGuid(), from.ProductId, "WIDE", null, null, 5m, "USD", 1));
            await suppliers.SaveChangesAsync();
        }

        var before = await StateAsync();
        (await harness.ImportAsync(CatalogImportHarness.ProductSheet(
            Row(("SKU", from.VariantSku), ("RecordType", "Variant"), ("ParentSKU", to.ParentSku), ("VariantOptions", "Duration=12 Months"), ("Operation", "Move"))))).AssertCompleted();
        Assert.NotEqual(before, await StateAsync());

        await harness.RestoreAsync(new((await LastAsync()).Id));

        Assert.Equal(before, await StateAsync());
        Assert.Equal(from.ProductId, harness.Relocator.Moved.Last(m => m.VariantId == from.VariantId).NewProductId);
    }

    [Fact]
    public async Task UndoingAMerge_BringsTheSourceProductBack()
    {
        var target = await SeedAsync();
        var source = await SeedAsync();
        await DoAsync("Setup", async db =>
        {
            db.ProductOptionGroups.RemoveRange(await db.ProductOptionGroups.Include(g => g.Options).Where(g => g.ProductId == target.ProductId).ToListAsync());
            db.ProductVariantOptions.RemoveRange(await db.ProductVariantOptions.Where(o => o.VariantId == target.VariantId).ToListAsync());
            db.ProductVariants.Remove(await db.ProductVariants.SingleAsync(v => v.Id == target.VariantId));
        });
        await using (var suppliers = harness.NewSuppliers())
        {
            suppliers.SupplierProductMappings.Add(SupplierProductMapping.Create(Guid.NewGuid(), source.ProductId, "WIDE", null, null, 5m, "USD", 1));
            await suppliers.SaveChangesAsync();
        }

        var before = await StateAsync();
        await harness.MergeAsync(target.ProductId, source.ProductId);
        Assert.NotEqual(before, await StateAsync());
        await harness.RestoreAsync(new((await LastAsync()).Id));
        Assert.Equal(before, await StateAsync());
    }

    [Fact]
    public async Task GoingBackToAPoint_UndoesEverythingSince_AndOneProductCanBeRestoredAlone()
    {
        var a = await SeedAsync();
        var b = await SeedAsync();
        var before = await StateAsync();
        var first = await DoAsync("BulkPrices", async db =>
        {
            foreach (var v in await db.ProductVariants.Where(v => v.Id == a.VariantId || v.Id == b.VariantId).ToListAsync())
            {
                v.SetPriceOverride(30m);
            }
        });
        Assert.Equal(CatalogOperationSource.Bulk, first.Source);
        await EditAsync(a, (p, v) => { v.SetPriceOverride(31m); p.SetSortOrder(8); });

        await harness.RestoreAsync(new(first.Id, Roots: [$"Product:{b.ProductId}"]));
        await using (var db = harness.NewContext())
        {
            Assert.Equal(10m, (await db.ProductVariants.SingleAsync(v => v.Id == b.VariantId)).PriceOverride);
            Assert.Equal(31m, (await db.ProductVariants.SingleAsync(v => v.Id == a.VariantId)).PriceOverride);
        }

        await harness.RestoreAsync(new(first.Id, CatalogRestoreScope.BackToBefore));
        Assert.Equal(before, await StateAsync());
    }

    /// <summary>The sheets and bulk actions people really use, through their own handlers: each has to be recorded in full.</summary>
    [Theory]
    [InlineData("pricing sheet")]
    [InlineData("category sheet")]
    [InlineData("internal category sheet")]
    [InlineData("filter sheet")]
    [InlineData("bulk variants")]
    [InlineData("bulk old price")]
    [InlineData("bulk internal category")]
    [InlineData("bulk badge")]
    public async Task UndoingARealSheetOrBulkAction_BringsBackTheExactState(string what)
    {
        var seed = await SeedAsync();
        var admin = new CatalogImportHarness.Admin();
        var collectionId = Guid.Empty;
        await DoAsync("Setup", db =>
        {
            var extra = ProductCollection.Create($"Extra {seed.Tag}");
            var filter = FilterDefinition.Create($"genre-{seed.Tag}", $"Genre {seed.Tag}", null);
            collectionId = extra.Id;
            db.AddRange(extra, filter, FilterValue.Create(filter.Id, "action", "Action", null, 0));
            return Task.CompletedTask;
        });
        var before = await StateAsync();

        BulkProductsRequest Bulk(string action) => new([seed.ProductId], null, null, null, false, action, null, null, 20m, collectionId, BadgeTextEn: "Hot");
        async Task Send<T>(Func<CatalogDbContext, Task<HAMBOX.SharedKernel.Results.Result<T>>> send)
        {
            await using var db = harness.NewContext();
            var result = await send(db);
            Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Description : null);
        }

        switch (what)
        {
            case "pricing sheet":
                (await harness.ImportAsync(
                    CatalogImportHarness.Sheet("Pricing", Row(("SKU", seed.VariantSku), ("Currency", "USD"), ("Cost Price", "3"), ("Normal Price", "9"), ("Sale Price", "7"), ("Elite Price", "6"))),
                    CatalogImportEntityType.Pricing)).AssertCompleted();
                break;
            case "category sheet":
                (await harness.ImportAsync(
                    CatalogImportHarness.Sheet("Categories", Row(("CategoryKey", seed.Slug), ("SortOrder", "42")), Row(("NameEN", $"Sub {seed.Tag}"), ("CategoryKey", $"sub-{seed.Tag}"), ("ParentCategoryKey", seed.Slug))),
                    CatalogImportEntityType.Categories)).AssertCompleted();
                break;
            case "internal category sheet":
                (await harness.ImportAsync(
                    CatalogImportHarness.Sheet("Collections", Row(("Name", $"Extra {seed.Tag}"), ("Description", "new"), ("SortOrder", "5"))),
                    CatalogImportEntityType.Collections)).AssertCompleted();
                break;
            case "filter sheet":
                await Send(db => new ImportProductFiltersCommandHandler(db, admin).Handle(
                    new ImportProductFiltersCommand(
                        new FilterSheet(["ProductId", $"Genre {seed.Tag}"], [[seed.ProductId.ToString(), "Action, Racing"]]),
                        "filters.xlsx", seed.Tag, FilterAssignMode.Merge, AllowNewValues: true, Apply: true), CancellationToken.None));
                break;
            case "bulk variants":
                await Send(db => new BulkUpdateProductVariantsCommandHandler(db, admin).Handle(
                    new BulkUpdateProductVariantsCommand(seed.ProductId, [seed.VariantId], 33m, ProductVariantStatus.Inactive), CancellationToken.None));
                break;
            default:
                await Send(db => new BulkProductsCommandHandler(db, null!, admin).Handle(
                    new BulkProductsCommand(Bulk(what switch { "bulk old price" => "set-old-price", "bulk badge" => "set-badge", _ => "assign-collection" })), CancellationToken.None));
                break;
        }

        var changed = await StateAsync();
        Assert.NotEqual(before, changed);
        await harness.RestoreAsync(new((await LastAsync()).Id));
        Assert.Equal(before, await StateAsync());
        await harness.RestoreAsync(new((await LastAsync()).Id));
        Assert.Equal(changed, await StateAsync());
    }

    [Fact]
    public async Task GoingBackToActive_NeedsAPrice()
    {
        var seed = await SeedAsync();
        var off = await EditAsync(seed, (_, v) => v.Deactivate());
        await EditAsync(seed, (p, v) => { v.SetPriceOverride(null); p.ChangePrice(0m); });
        var plan = await harness.PreviewRestoreAsync(new(off.Id));
        Assert.Contains("without a price", plan.Rows.Single().Reason);
    }

    [Fact]
    public async Task TenThousandRows_AreRecordedAndUndone()
    {
        var seed = await SeedAsync();
        var before = await StateAsync();
        var rows = new List<Dictionary<string, string>>();
        for (var p = 0; p < 1000; p++)
        {
            rows.Add(Row(("SKU", $"BIG-{seed.Tag}-{p}"), ("NameEN", $"Big {seed.Tag} {p}"), ("RecordType", "Parent"), ("ParentSKU", ""), ("PrimaryCategory", seed.Slug), ("VariantGroups", "Region"), ("VariantOptions", ""), ("NormalPrice", "")));
            rows.AddRange(Enumerable.Range(0, 9).Select(v => Row(
                ("SKU", $"BIG-{seed.Tag}-{p}-{v}"), ("NameEN", ""), ("RecordType", "Variant"), ("ParentSKU", $"BIG-{seed.Tag}-{p}"), ("PrimaryCategory", ""), ("VariantGroups", ""), ("VariantOptions", $"Region=R{v}"), ("NormalPrice", "5"))));
        }

        var clock = Stopwatch.StartNew();
        (await harness.ImportAsync(CatalogImportHarness.ProductSheet([.. rows]))).AssertCompleted();
        output.WriteLine($"HIST import {clock.Elapsed.TotalSeconds:0.0}s");
        var import = await LastAsync();
        clock.Restart();
        var plan = await harness.PreviewRestoreAsync(new(import.Id));
        output.WriteLine($"HIST preview {clock.Elapsed.TotalSeconds:0.0}s, {plan.RemoveCount} records");
        clock.Restart();
        await harness.RestoreAsync(new(import.Id), plan.Fingerprint);
        output.WriteLine($"HIST undo {clock.Elapsed.TotalSeconds:0.0}s");
        Assert.Equal(before, await StateAsync());
    }
}
