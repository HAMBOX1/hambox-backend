using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HAMBOX.Application.Abstractions;
using HAMBOX.Application.Variants;
using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.BulkEdit;
using HAMBOX.Modules.Catalog.Application.Features.History;
using HAMBOX.Modules.Catalog.Application.Features.Inventory;
using HAMBOX.Modules.Catalog.Application.Features.Products;
using HAMBOX.Modules.Catalog.Application.Features.Structure;
using HAMBOX.Modules.Catalog.Application.Services;
using HAMBOX.Modules.Catalog.Domain.Enums;
using HAMBOX.Modules.Catalog.Domain.Filters;
using HAMBOX.Modules.Catalog.Domain.History;
using HAMBOX.Modules.Catalog.Domain.Instructions;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Products;
using HAMBOX.Modules.Catalog.Infrastructure.History;
using HAMBOX.Modules.Catalog.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HAMBOX.Modules.Catalog.Infrastructure.Structure;

/// <summary>
/// Moves variants between products. Detach, attach, move, split and consolidate are the same thing with a different destination: the
/// variant's row stays, so its id, SKU, codes, orders and supplier links do too, and only its product, options and position change.
/// The preview runs the same code and throws the result away.
/// </summary>
internal sealed class CatalogStructureEditor(
    CatalogDbContext db,
    ICatalogSuppliersTransactionService suppliersTransaction,
    IVariantSupplierLinkMover supplierLinks,
    ICommerceVariantRelocator commerce,
    CatalogOperationContext operation,
    ICurrentUserService currentUser,
    ILogger<CatalogStructureEditor> logger) : ICatalogStructureEditor
{
    public const int MaxVariants = 2_000;

    /// <summary>What applies to a variant (or a product) for everything a variant can take from its product.</summary>
    private sealed record Content(
        string DescriptionEn, string DescriptionAr, Guid Category, HashSet<Guid> Categories, HashSet<Guid> Collections,
        Dictionary<Guid, HashSet<Guid>> Filters, EffectiveLimits Limits, string? Image);

    private sealed class Moving
    {
        public required ProductVariant Variant { get; init; }
        public required StructureItem Item { get; init; }
        public required Product From { get; init; }
        public required Content Before { get; init; }
        public required string NameEnBefore { get; init; }
        public required string NameArBefore { get; init; }
        public required decimal PriceBefore { get; init; }
        public required bool LiveBefore { get; init; }
        public required List<StructureOptionView> OptionsBefore { get; init; }
        public Product? To { get; set; }
        public List<string> Kept { get; } = [];
        public List<BulkEditNote> Notes { get; } = [];
        public bool Blocked { get; private set; }

        public void Note(string code, string text, params string[] args) => Notes.Add(new(code, text, args));

        public void Block(string code, string text, params string[] args)
        {
            Blocked = true;
            Notes.Insert(0, new(code, text, args));
        }
    }

    private sealed class Parent
    {
        public required Product Product { get; init; }
        public bool IsNew { get; init; }
        public required string StatusBefore { get; init; }
        public int VariantsBefore { get; init; }
        public List<BulkEditNote> Notes { get; } = [];
        public bool Blocked { get; private set; }

        public void Block(string code, string text, params string[] args)
        {
            Blocked = true;
            Notes.Insert(0, new(code, text, args));
        }
    }

    private sealed class Work
    {
        public required string Fingerprint { get; init; }
        public required Dictionary<Guid, Product> Products { get; init; }
        public required Dictionary<Guid, List<ProductOptionGroup>> Groups { get; init; }
        public required List<ProductVariant> Variants { get; init; }
        public required ILookup<Guid, ProductFilterValue> Filters { get; init; }
        public required Dictionary<Guid, ProductInstructions> Guides { get; init; }
        public required ILookup<Guid, ProductInstructions> VariantGuides { get; init; }
        public required IReadOnlyDictionary<Guid, ProductTerms> Terms { get; init; }
        public required List<Moving> Moving { get; init; }
        public required Dictionary<Guid, Parent> Parents { get; init; }
        public Dictionary<Guid, Content> NewContent { get; } = [];
        public bool Blocked => Moving.Exists(m => m.Blocked) || Parents.Values.Any(p => p.Blocked);
        public int BlockedCount => Moving.Count(m => m.Blocked) + Parents.Values.Count(p => p.Blocked);
    }

    public async Task<StructurePlan> PreviewAsync(StructureRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return Describe(request, await PlanAsync(request, cancellationToken));
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    public async Task<StructureResult> RunAsync(StructureRequest request, string expectedFingerprint, CancellationToken cancellationToken)
    {
        operation.Name = request.Target switch
        {
            StructureTarget.Separate => "DetachVariants",
            StructureTarget.New => "SplitVariants",
            _ => "MoveVariants",
        };
        operation.Source = CatalogOperationSource.Manual;
        operation.Header = null;
        List<VariantMove> moves = [];
        List<Guid> products = [];
        var count = 0;
        try
        {
            await suppliersTransaction.ExecuteAsync(
                async ct =>
                {
                    db.ChangeTracker.Clear();
                    var work = await PlanAsync(request, ct);
                    if (work.Fingerprint != expectedFingerprint)
                    {
                        throw new StructureBlockedException(
                            "Stale", "The catalog changed after this was checked, so nothing was changed. Check it again to see what it would do now.");
                    }

                    if (work.Blocked)
                    {
                        var first = work.Moving.Where(m => m.Blocked).SelectMany(m => m.Notes).Concat(work.Parents.Values.Where(p => p.Blocked).SelectMany(p => p.Notes)).First();
                        throw new StructureBlockedException("Blocked", $"Nothing was changed. {first.Text}");
                    }

                    moves = work.Moving.Where(m => m.To!.Id != m.From.Id).Select(m => new VariantMove(m.Variant.Id, m.From.Id, m.To!.Id)).ToList();
                    products = work.Moving.Select(m => m.To!.Id).Distinct().ToList();
                    count = work.Moving.Count;
                    foreach (var product in work.Parents.Values.Select(p => p.Product))
                    {
                        product.RecordAdminEdit(currentUser.UserId, currentUser.DisplayName);
                    }

                    foreach (var moved in work.Moving)
                    {
                        db.InventoryAuditLogs.Add(InventoryAuditLog.Create(
                            InventoryAuditAction.VariantUpdated, productId: moved.To!.Id, variantId: moved.Variant.Id, performedByUserId: currentUser.UserId,
                            details: JsonSerializer.Serialize(new { operation = operation.Name, from = moved.From.Id, to = moved.To.Id })));
                    }

                    await supplierLinks.MoveAsync(moves, ct, sourcesRemain: true);
                    await db.SaveChangesAsync(ct);
                },
                cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new StructureBlockedException("Stale", "Someone changed one of these products at the same moment, so nothing was changed. Check it again.");
        }

        // Carts, alerts and agreed prices are not catalog data. The move is done, so a failure here is logged and can be repeated.
        foreach (var move in moves)
        {
            try
            {
                await commerce.MoveVariantAsync(move.VariantId, move.ToProductId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Variant {VariantId} moved to {ProductId} but its cart, alert or price rows did not follow", move.VariantId, move.ToProductId);
            }
        }

        return new(products, count, operation.Header?.Id);
    }

    // ---------- the plan ----------

    private async Task<Work> PlanAsync(StructureRequest request, CancellationToken cancellationToken)
    {
        Check(request);
        var work = await LoadAsync(request, cancellationToken);
        foreach (var id in (request.ProductIds ?? []).Distinct().Where(id => !work.Variants.Exists(v => v.ProductId == id)))
        {
            work.Parents[id].Block("NoVariant", $"{work.Products[id].NameEn} has no variant, so it has nothing that can be sold or moved. Add one to it first.", work.Products[id].NameEn);
        }

        if (work.Moving.Count == 0)
        {
            return work;
        }

        var untouched = work.Variants.Where(v => work.Moving.TrueForAll(m => m.Variant != v)).ToList();
        switch (request.Target)
        {
            case StructureTarget.Separate:
                work.Moving.ForEach(m => Detach(m, request, work));
                break;
            case StructureTarget.New:
                Together(CreateShared(request, work), request, work, []);
                break;
            default:
                var target = work.Products[request.TargetProductId!.Value];
                if (target.Status == ProductStatus.Archived)
                {
                    work.Parents[target.Id].Block("TargetArchived", $"{target.NameEn} is archived. Restore it first.", target.NameEn);
                }

                Together(target, request, work, untouched.Where(v => v.ProductId == target.Id).ToList());
                break;
        }

        Settle(request, work, untouched);
        return work;
    }

    private static void Check(StructureRequest request)
    {
        static StructureBlockedException Invalid(string message) => new("Invalid", message);
        if (request.Items.Count == 0 && request.ProductIds is not { Count: > 0 })
        {
            throw new StructureBlockedException("Empty", "Nothing is selected.");
        }

        if (request.Items.GroupBy(i => i.VariantId).Any(g => g.Count() > 1))
        {
            throw Invalid("A variant is listed twice.");
        }

        if (!Enum.IsDefined(request.Target) || (request.Target == StructureTarget.Existing && request.TargetProductId is null))
        {
            throw Invalid("Choose the product to move to.");
        }

        // Among others it may be the one that takes them in.
        if (request.Target == StructureTarget.Existing && request.Items.Count == 0 && request.ProductIds!.All(id => id == request.TargetProductId))
        {
            throw Invalid("A product can't be moved into itself.");
        }

        if (request.Target == StructureTarget.New && request.NewParent?.NameEn.Trim() is null or "")
        {
            throw Invalid("Give the new product a name.");
        }

        if (request.NewParent is { } parent && (parent.NameEn.Length > 200 || parent.NameAr?.Length > 200))
        {
            throw Invalid("A product's name can't be longer than 200 letters.");
        }

        foreach (var option in request.Items.SelectMany(i => i.Options ?? []))
        {
            if (string.IsNullOrWhiteSpace(option.Group) || string.IsNullOrWhiteSpace(option.Value) || option.Group.Length > 100 || option.Value.Length > 100)
            {
                throw Invalid("Every option needs a group and a value of up to 100 letters.");
            }
        }
    }

    private async Task<Work> LoadAsync(StructureRequest request, CancellationToken cancellationToken)
    {
        var asked = request.Items.Select(i => i.VariantId).ToList();
        var productIds = await db.ProductVariants.Where(v => asked.Contains(v.Id) && !v.IsDeleted).Select(v => v.ProductId).Distinct().ToListAsync(cancellationToken);
        productIds = productIds.Union(request.ProductIds ?? []).ToList();
        if (request.Target == StructureTarget.Existing)
        {
            productIds = productIds.Union([request.TargetProductId!.Value]).ToList();
        }

        await HoldAsync(productIds, cancellationToken);
        var products = await db.Products.AsTracking().AsSplitQuery().Include(p => p.AdditionalCategories).Include(p => p.Collections).Include(p => p.Images)
            .Where(p => productIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
        var variants = await db.ProductVariants.AsTracking().AsSplitQuery().Include(v => v.SelectedOptions).Include(v => v.Categories).Include(v => v.Collections)
            .Include(v => v.Filters).Include(v => v.FilterValues)
            .Where(v => productIds.Contains(v.ProductId) && !v.IsDeleted).OrderBy(v => v.SortOrder).ThenBy(v => v.Sku).ToListAsync(cancellationToken);
        if (products.Count != productIds.Count)
        {
            throw new StructureBlockedException("Invalid", "One of the products no longer exists.");
        }

        if (asked.Exists(id => variants.TrueForAll(v => v.Id != id)))
        {
            throw new StructureBlockedException("Invalid", "One of the variants no longer exists.");
        }

        if (request.NewParent?.CategoryId is { } category && !await db.Categories.AnyAsync(c => c.Id == category, cancellationToken))
        {
            throw new StructureBlockedException("Invalid", "The chosen category no longer exists.");
        }

        var groups = (await db.ProductOptionGroups.AsTracking().Include(g => g.Options).Where(g => productIds.Contains(g.ProductId)).ToListAsync(cancellationToken))
            .GroupBy(g => g.ProductId).ToDictionary(g => g.Key, g => g.OrderBy(x => x.SortOrder).ToList());
        var filters = (await db.ProductFilterValues.AsTracking().Where(f => productIds.Contains(f.ProductId)).ToListAsync(cancellationToken)).ToLookup(f => f.ProductId);
        var terms = await commerce.GetTermsAsync(productIds, cancellationToken);

        // In the order they were listed; whole products follow in their own order.
        var wanted = request.Items.ToList();
        wanted.AddRange((request.ProductIds ?? []).Distinct().SelectMany(id => variants.Where(v => v.ProductId == id && !asked.Contains(v.Id))).Select(v => new StructureItem(v.Id)));
        if (wanted.Count > MaxVariants)
        {
            throw new StructureBlockedException("TooMany", $"Up to {MaxVariants:N0} variants can be moved at once.");
        }

        var ids = wanted.Select(i => i.VariantId).ToList();
        var guides = await db.ProductInstructions.AsTracking().Where(i => (i.VariantId == null && productIds.Contains(i.ProductId)) || (i.VariantId != null && ids.Contains(i.VariantId.Value)))
            .ToListAsync(cancellationToken);
        var fingerprint = Fingerprint(request, terms);
        var byId = variants.ToDictionary(v => v.Id);
        return new Work
        {
            Fingerprint = fingerprint,
            Products = products,
            Groups = groups,
            Variants = variants,
            Filters = filters,
            Guides = guides.Where(g => g.VariantId is null).ToDictionary(g => g.ProductId),
            VariantGuides = guides.Where(g => g.VariantId is not null).ToLookup(g => g.VariantId!.Value),
            Terms = terms,
            Parents = products.Values.ToDictionary(p => p.Id, p => new Parent
            {
                Product = p, StatusBefore = p.Status.ToString(), VariantsBefore = variants.Count(v => v.ProductId == p.Id),
            }),
            Moving = wanted.Select(item =>
            {
                var variant = byId[item.VariantId];
                var from = products[variant.ProductId];
                var own = groups.GetValueOrDefault(from.Id, []);
                return new Moving
                {
                    Variant = variant,
                    Item = item,
                    From = from,
                    Before = ContentOf(from, filters[from.Id], variant),
                    NameEnBefore = VariantContent.NameEn(variant, from, own),
                    NameArBefore = VariantContent.NameAr(variant, from, own),
                    PriceBefore = variant.PriceOverride ?? from.Price,
                    LiveBefore = Live(variant, from),
                    OptionsBefore = Views(variant, own),
                };
            }).ToList(),
        };
    }

    /// <summary>
    /// During a run nobody else can change these products, their variants or their options, or add a variant to one of them, until it
    /// is saved. A preview holds nothing.
    /// </summary>
    private async Task HoldAsync(List<Guid> productIds, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
        {
            return;
        }

        var ids = JsonSerializer.Serialize(productIds);

        // By the clustered key: a lock on another index would not stop a write to the row itself.
        await db.Database.SqlQuery<Guid>($"""
            SELECT Id AS Value FROM catalog.Products WITH (UPDLOCK, FORCESEEK(1(Id)))
            WHERE Id IN (SELECT CAST(value AS uniqueidentifier) FROM OPENJSON({ids}))
            """).ToListAsync(cancellationToken);
        await db.Database.SqlQuery<Guid>($"""
            SELECT Id AS Value FROM catalog.ProductVariants WITH (UPDLOCK, FORCESEEK(1(Id)))
            WHERE Id IN (SELECT v.Id FROM catalog.ProductVariants v WITH (UPDLOCK, HOLDLOCK) WHERE v.ProductId IN (SELECT CAST(value AS uniqueidentifier) FROM OPENJSON({ids})))
            """).ToListAsync(cancellationToken);
        await db.Database.SqlQuery<Guid>($"""
            SELECT Id AS Value FROM catalog.ProductOptionGroups WITH (UPDLOCK, HOLDLOCK)
            WHERE ProductId IN (SELECT CAST(value AS uniqueidentifier) FROM OPENJSON({ids}))
            """).ToListAsync(cancellationToken);
    }

    /// <summary>Everything the decision is made from, as it was when it was loaded.</summary>
    private string Fingerprint(StructureRequest request, IReadOnlyDictionary<Guid, ProductTerms> terms)
    {
        var lines = db.ChangeTracker.Entries().Where(e => CatalogHistoryModel.Covers(e.Metadata.ClrType)).Select(entry =>
        {
            var values = new JsonObject();
            foreach (var property in CatalogHistoryModel.Properties(entry.Metadata))
            {
                values[property.Name] = CatalogHistoryModel.ToJson(property, entry.Property(property.Name).CurrentValue);
            }

            return $"{entry.Metadata.ClrType.Name}|{CatalogHistoryModel.Key(entry)}|{CatalogHistoryModel.Write(values)}";
        }).Order(StringComparer.Ordinal).Prepend(JsonSerializer.Serialize(terms.OrderBy(t => t.Key))).Prepend(JsonSerializer.Serialize(request));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
    }

    // ---------- destinations ----------

    /// <summary>A product of its own that says everything the variant said, whether that came from the variant or from its product.</summary>
    private void Detach(Moving moving, StructureRequest request, Work work)
    {
        string nameEn = moving.Item.NameEn?.Trim() is { Length: > 0 } en ? en : moving.NameEnBefore, nameAr = moving.Item.NameAr?.Trim() is { Length: > 0 } ar ? ar : moving.NameArBefore;
        if (nameEn.Length > 200 || nameAr.Length > 200)
        {
            moving.Block("NameTooLong", "The new product's name would be longer than 200 letters. Give it a shorter one.");
            (nameEn, nameAr) = (nameEn[..Math.Min(200, nameEn.Length)], nameAr[..Math.Min(200, nameAr.Length)]);
        }

        var variant = moving.Variant;
        var product = CreateFrom(moving.From, moving.Before, nameEn, nameAr, moving.PriceBefore, work);
        product.SetSortOrder(moving.From.SortOrder);
        if (work.VariantGuides[variant.Id].All(g => !g.IsPublished))
        {
            CopyGuide(moving.From, product, work);
        }

        // Its product says it all now, so the variant follows it and there is one place to edit.
        variant.SetNames(null, null);
        variant.SetDescriptions(null, null);
        variant.SetImage(null);
        variant.SetCategory(null);
        variant.SetCategories(null);
        variant.SetCollections(null);
        variant.Filters.Select(f => f.FilterId).ToList().ForEach(id => variant.SetFilter(id, null));
        variant.InheritLimits();
        variant.SetOptions([]);
        Move(moving, product, 0, work);
        PublishIfAsked(product, [moving], request, work);
    }

    private Product CreateShared(StructureRequest request, Work work)
    {
        var from = work.Moving[0].From;
        var content = ContentOf(from, work.Filters[from.Id], null);
        if (request.NewParent!.CategoryId is { } category)
        {
            content = content with { Category = category };
        }

        var product = CreateFrom(from, content, request.NewParent.NameEn.Trim(), request.NewParent.NameAr?.Trim() ?? string.Empty, from.Price, work);
        product.SetParentProduct(true);
        product.SetSortOrder(from.SortOrder);
        CopyGuide(from, product, work);
        return product;
    }

    private Product CreateFrom(Product source, Content content, string nameEn, string nameAr, decimal price, Work work)
    {
        var product = Product.Create(nameAr, nameEn, content.DescriptionAr, content.DescriptionEn, price, content.Category);
        product.SetAdditionalCategories(content.Categories.Where(c => c != content.Category));
        product.SetCollections(content.Collections);
        product.SetPurchaseControls(content.Limits.PerOrder, content.Limits.PerUserPerDay, content.Limits.RequiresManualReview, content.Limits.ExemptMembers);
        product.SetAdditionalDescription(source.AdditionalDescriptionEn, source.AdditionalDescriptionAr);
        product.SetUsageInstructions(source.UsageInstructionsHtml);
        product.SetBadge(source.BadgeTextEn, source.BadgeTextAr, source.BadgeColor);
        product.ScheduleRelease(source.PublicReleaseOnUtc);

        // The stored files are shared: removing a picture from a product never deletes its file.
        var images = source.Images.OrderBy(i => i.DisplayOrder).ToList();
        var order = 0;
        if (content.Image is not null && images.TrueForAll(i => i.Url != content.Image))
        {
            product.AddImage(content.Image, content.Image, "variant-picture", "image/*", 0, order++, true);
        }

        foreach (var image in images)
        {
            product.AddImage(image.Url, image.StorageKey, image.FileName, image.ContentType, image.FileSizeBytes, order++, image.Url == content.Image && product.Images.All(i => !i.IsPrimary));
        }

        db.Products.Add(product);
        db.ProductFilterValues.AddRange(content.Filters.SelectMany(f => f.Value.Select(value => ProductFilterValue.Create(product.Id, f.Key, value))));
        work.Parents[product.Id] = new Parent { Product = product, IsNew = true, StatusBefore = string.Empty };
        work.Groups[product.Id] = [];
        work.NewContent[product.Id] = content;
        return product;
    }

    private void CopyGuide(Product from, Product to, Work work)
    {
        if (work.Guides.GetValueOrDefault(from.Id) is not { IsPublished: true } guide)
        {
            return;
        }

        var copy = ProductInstructions.CreateDraft(to.Id, null, guide.Title, guide.ContentHtml);
        copy.Publish();
        db.ProductInstructions.Add(copy);
        work.Guides[to.Id] = copy;
    }

    /// <summary>All of them under one product, next to the variants (<paramref name="others"/>) that are there already.</summary>
    private void Together(Product target, StructureRequest request, Work work, List<ProductVariant> others)
    {
        var groups = work.Groups.TryGetValue(target.Id, out var existing) ? existing : work.Groups[target.Id] = [];
        var complete = others.Where(v => IsComplete(v, groups)).ToList();
        var hadGroups = groups.Count > 0;
        var isNew = work.Parents[target.Id].IsNew;
        var inherited = work.NewContent.TryGetValue(target.Id, out var created) ? created : ContentOf(target, work.Filters[target.Id], null);
        var order = others.Select(v => v.SortOrder).DefaultIfEmpty(-1).Max();
        foreach (var moving in work.Moving)
        {
            Choose(moving, groups, hadGroups, target, work);
            if (moving.From.Id == target.Id)
            {
                moving.To = target;
                if (moving.Item.Options is null && request.ProductIds?.Contains(target.Id) != true)
                {
                    moving.Block("AlreadyThere", $"{moving.Variant.Sku} already belongs to this product.", moving.Variant.Sku);
                }

                continue;
            }

            if (request.KeepContent)
            {
                Keep(moving, inherited, keepCategory: !(isNew && request.NewParent?.CategoryId is not null));
                KeepGuide(moving, target, work);
            }

            CheckWhoMayBuy(moving, target, isNew, work);
            Move(moving, target, ++order, work);
        }

        if (isNew)
        {
            PublishIfAsked(target, work.Moving, request, work);
        }

        var seen = new Dictionary<string, ProductVariant>();
        foreach (var variant in others)
        {
            seen.TryAdd(Combination(variant), variant);
        }

        foreach (var moving in work.Moving)
        {
            if (VariantCombinationHelper.FindMissingGroups(moving.Variant.SelectedOptions.Select(o => o.OptionId).ToList(), groups) is { Count: > 0 } missing)
            {
                var names = string.Join(", ", missing.Select(g => g.DisplayName));
                moving.Block("MissingOptions", $"{moving.Variant.Sku} needs a choice for: {names}.", moving.Variant.Sku, names);
            }
            else if (!seen.TryAdd(Combination(moving.Variant), moving.Variant))
            {
                var twin = seen[Combination(moving.Variant)].Sku;
                moving.Block("SameOptions", $"{moving.Variant.Sku} would have the same options as {twin}.", moving.Variant.Sku, twin);
            }
        }

        if (complete.Find(v => !IsComplete(v, groups)) is { } left)
        {
            work.Parents[target.Id].Block(
                "OthersIncomplete", $"The new options would leave the variants already in {target.NameEn} without a choice (for example {left.Sku}).", target.NameEn, left.Sku);
        }

        if (others.Count + work.Moving.Count > VariantCombinationHelper.MaxVariantsPerProduct)
        {
            work.Parents[target.Id].Block("TooManyVariants", $"A product can have up to {VariantCombinationHelper.MaxVariantsPerProduct:N0} variants.");
        }
    }

    private static string Combination(ProductVariant variant) => VariantCombinationHelper.NormalizeCombinationKey(variant.SelectedOptions.Select(o => o.OptionId));

    private static bool IsComplete(ProductVariant variant, IReadOnlyList<ProductOptionGroup> groups) =>
        VariantCombinationHelper.FindMissingGroups(variant.SelectedOptions.Select(o => o.OptionId).ToList(), groups).Count == 0
        && VariantContent.OrderedOptions(variant, groups).Count == variant.SelectedOptions.Count;

    // ---------- options ----------

    /// <summary>Gives the variant its options in the target, using the groups and values that are there and adding the ones that aren't.</summary>
    private void Choose(Moving moving, List<ProductOptionGroup> groups, bool hadGroups, Product target, Work work)
    {
        var source = work.Groups.GetValueOrDefault(moving.From.Id, []);
        List<(ProductOptionGroup? From, ProductOption? Option, string Group, string Value)> wanted;
        if (moving.Item.Options is { } chosen)
        {
            wanted = chosen.Select(o =>
            {
                // The source knows the Arabic names; its own group comes first, then any product's in this move.
                var known = source.Concat(work.Moving.SelectMany(m => work.Groups.GetValueOrDefault(m.From.Id, []))).Where(g => IsGroup(g, o.Group)).ToList();
                var option = known.SelectMany(g => g.Options).FirstOrDefault(x => IsOption(x, o.Value));
                return (known.Find(g => option is not null && g.Id == option.OptionGroupId) ?? known.FirstOrDefault(), option, o.Group.Trim(), o.Value.Trim());
            }).ToList();
        }
        else
        {
            var byId = source.ToDictionary(g => g.Id);
            wanted = VariantContent.OrderedOptions(moving.Variant, source).Select(o => ((ProductOptionGroup?)byId[o.OptionGroupId], (ProductOption?)o, byId[o.OptionGroupId].Key, o.Label)).ToList();
            if (hadGroups && moving.From.Id != target.Id)
            {
                foreach (var dropped in wanted.Where(w => !groups.Exists(g => IsGroup(g, w.Group) || IsGroup(g, w.From!.DisplayName))).ToList())
                {
                    wanted.Remove(dropped);
                    moving.Note("OptionDropped", $"The new product has no {dropped.From!.DisplayName}, so \"{dropped.Value}\" is left out.", dropped.From.DisplayName, dropped.Value);
                }
            }
        }

        var picked = new List<ProductOption>();
        var open = groups.Where(g => g.ParentOptionId is null).ToList();
        var used = new HashSet<Guid>();
        while (wanted.Count > 0)
        {
            // A group that belongs to an option can only be answered once that option is chosen.
            var index = wanted.FindIndex(w => open.Exists(g => Matches(g, w)));
            var next = wanted[Math.Max(index, 0)];
            wanted.RemoveAt(Math.Max(index, 0));
            var group = index >= 0 ? open.Find(g => Matches(g, next))! : AddGroup(target, groups, next.From, next.Group);
            if (!used.Add(group.Id))
            {
                moving.Block("SameGroupTwice", $"{moving.Variant.Sku} has two values for {group.DisplayName}.", moving.Variant.Sku, group.DisplayName);
                continue;
            }

            if (index < 0)
            {
                open.Add(group);
            }

            var option = group.Options.FirstOrDefault(o => IsOption(o, next.Value) || (next.Option is not null && (IsOption(o, next.Option.Label) || IsOption(o, next.Option.Value))))
                ?? AddOption(group, next.Option, next.Value);
            picked.Add(option);
            open.AddRange(groups.Where(g => g.ParentOptionId == option.Id));
        }

        moving.Variant.SetOptions(picked.Select(o => o.Id));

        static bool Matches(ProductOptionGroup group, (ProductOptionGroup? From, ProductOption? Option, string Group, string Value) wanted) =>
            IsGroup(group, wanted.Group) || (wanted.From is not null && (IsGroup(group, wanted.From.Key) || IsGroup(group, wanted.From.DisplayName)));
    }

    private static bool IsGroup(ProductOptionGroup group, string text) => Same(group.Key, text) || Same(group.DisplayName, text) || Same(group.DisplayNameAr, text);

    private static bool IsOption(ProductOption option, string text) => Same(option.Value, text) || Same(option.Label, text) || Same(option.LabelAr, text);

    private static bool Same(string? known, string text) => string.Equals(known?.Trim(), text.Trim(), StringComparison.OrdinalIgnoreCase);

    private ProductOptionGroup AddGroup(Product target, List<ProductOptionGroup> groups, ProductOptionGroup? from, string name)
    {
        var last = groups.Where(g => g.ParentOptionId is null).Select(g => g.SortOrder).DefaultIfEmpty(-1).Max();
        var group = ProductOptionGroup.Create(
            target.Id, from?.Key ?? name, from?.DisplayName ?? name, last + 1, from?.IsRequired ?? true, null, from?.DisplayNameAr);
        if (from is not null)
        {
            group.Update(group.DisplayName, group.SortOrder, group.IsRequired, from.DescriptionHtml, from.DisplayNameAr);
            group.SetShowDescriptionInline(from.ShowDescriptionInline);
        }

        db.ProductOptionGroups.Add(group);
        groups.Add(group);
        return group;
    }

    private ProductOption AddOption(ProductOptionGroup group, ProductOption? from, string label)
    {
        var order = from is not null && group.Options.All(o => o.SortOrder != from.SortOrder) ? from.SortOrder : group.Options.Select(o => o.SortOrder).DefaultIfEmpty(-1).Max() + 1;
        var option = group.AddOption(from?.Value ?? label, from?.Label ?? label, order);
        option.Update(option.Label, order, from?.DescriptionHtml, from?.LabelAr);
        option.SetShowDescriptionInline(from?.ShowDescriptionInline ?? false);
        db.ProductOptions.Add(option);
        return option;
    }

    // ---------- content ----------

    private static Content ContentOf(Product product, IEnumerable<ProductFilterValue> filters, ProductVariant? variant)
    {
        var answers = filters.GroupBy(f => f.FilterId).ToDictionary(g => g.Key, g => g.Select(f => f.FilterValueId).ToHashSet());
        foreach (var own in variant?.Filters ?? [])
        {
            answers[own.FilterId] = variant!.FilterValues.Where(v => v.FilterId == own.FilterId).Select(v => v.FilterValueId).ToHashSet();
        }

        return new Content(
            variant?.DescriptionEn ?? product.DescriptionEn,
            variant?.DescriptionAr ?? product.DescriptionAr,
            variant?.CategoryId ?? product.CategoryId,
            variant is { HasOwnCategories: true } ? variant.Categories.Select(c => c.CategoryId).ToHashSet() : product.AdditionalCategories.Select(c => c.CategoryId).ToHashSet(),
            variant is { HasOwnCollections: true } ? variant.Collections.Select(c => c.CollectionId).ToHashSet() : product.Collections.Select(c => c.CollectionId).ToHashSet(),
            answers,
            VariantContent.Limits(variant, product),
            variant?.ImageUrl ?? product.Images.OrderByDescending(i => i.IsPrimary).ThenBy(i => i.DisplayOrder).FirstOrDefault()?.Url);
    }

    /// <summary>What it took from the old product and would now read differently becomes its own. Its names are built again, never frozen.</summary>
    private static void Keep(Moving moving, Content parent, bool keepCategory)
    {
        var (variant, before) = (moving.Variant, moving.Before);
        if (before.DescriptionEn != (variant.DescriptionEn ?? parent.DescriptionEn) || before.DescriptionAr != (variant.DescriptionAr ?? parent.DescriptionAr))
        {
            variant.SetDescriptions(before.DescriptionEn, before.DescriptionAr);
            moving.Kept.Add("Description");
        }

        if (keepCategory && before.Category != (variant.CategoryId ?? parent.Category))
        {
            variant.SetCategory(before.Category);
            moving.Kept.Add(nameof(variant.CategoryId));
        }

        if (!variant.HasOwnCategories && !before.Categories.SetEquals(parent.Categories))
        {
            variant.SetCategories(before.Categories);
            moving.Kept.Add(nameof(variant.Categories));
        }

        if (!variant.HasOwnCollections && !before.Collections.SetEquals(parent.Collections))
        {
            variant.SetCollections(before.Collections);
            moving.Kept.Add(nameof(variant.Collections));
        }

        var own = variant.Filters.Select(f => f.FilterId).ToHashSet();
        foreach (var filter in before.Filters.Keys.Union(parent.Filters.Keys).Where(f => !own.Contains(f)).ToList())
        {
            HashSet<Guid> was = before.Filters.GetValueOrDefault(filter, []);
            if (!was.SetEquals(parent.Filters.GetValueOrDefault(filter, [])))
            {
                variant.SetFilter(filter, was);
                if (!moving.Kept.Contains(nameof(variant.Filters)))
                {
                    moving.Kept.Add(nameof(variant.Filters));
                }
            }
        }

        if (!variant.HasOwnLimits && before.Limits != parent.Limits)
        {
            variant.SetLimits(before.Limits.PerOrder, before.Limits.PerUserPerDay, before.Limits.RequiresManualReview, before.Limits.ExemptMembers);
            moving.Kept.Add("Limits");
        }

        if (variant.ImageUrl is null && before.Image is not null && before.Image != parent.Image)
        {
            variant.SetImage(before.Image);
            moving.Kept.Add(nameof(variant.ImageUrl));
        }
    }

    /// <summary>What buyers read after paying came from the old product, so the variant gets its own copy when the new one says something else.</summary>
    private void KeepGuide(Moving moving, Product target, Work work)
    {
        if (work.VariantGuides[moving.Variant.Id].Any() || work.Guides.GetValueOrDefault(moving.From.Id) is not { IsPublished: true } guide)
        {
            return;
        }

        if (work.Guides.GetValueOrDefault(target.Id) is { IsPublished: true } same && same.Title == guide.Title && same.ContentHtml == guide.ContentHtml)
        {
            return;
        }

        var copy = ProductInstructions.CreateDraft(target.Id, moving.Variant.Id, guide.Title, guide.ContentHtml);
        copy.Publish();
        db.ProductInstructions.Add(copy);
        moving.Kept.Add("Instructions");
    }

    // ---------- the move itself ----------

    private static void Move(Moving moving, Product target, int sortOrder, Work work)
    {
        // A price it took from its product stays what it was. Next to an equal price it can go on following.
        var follows = work.Parents[target.Id].IsNew && target.Price == moving.From.Price;
        moving.Variant.MoveToProduct(target.Id, follows ? null : moving.From.Price, sortOrder);
        moving.To = target;
        foreach (var guide in work.VariantGuides[moving.Variant.Id])
        {
            guide.MoveToProduct(target.Id);
        }

        var terms = work.Terms[moving.From.Id];
        if (terms.BusinessPrices + terms.Rules > 0)
        {
            moving.Note(
                "TermsStay", $"{moving.From.NameEn} has business prices, promotions or Stars rules for the whole product. They don't come along.", moving.From.NameEn);
        }
    }

    /// <summary>A product only some members may buy must not become open to everyone by moving what it sells.</summary>
    private static void CheckWhoMayBuy(Moving moving, Product target, bool isNew, Work work)
    {
        var from = work.Terms[moving.From.Id].PlanIds;
        IReadOnlyList<Guid> to = isNew ? [] : work.Terms[target.Id].PlanIds;
        if (isNew)
        {
            return;
        }

        if (from.Count > 0 && (to.Count == 0 || to.Except(from).Any()))
        {
            moving.Block("MembersOnly", $"Only some members may buy {moving.From.NameEn}, and more people could buy it under {target.NameEn}.", moving.From.NameEn, target.NameEn);
        }
        else if (to.Count > 0 && !to.ToHashSet().SetEquals(from))
        {
            moving.Note("MembersOnlyTarget", $"Only some members may buy {target.NameEn}, so that goes for this variant too.", target.NameEn);
        }
    }

    private static void PublishIfAsked(Product product, List<Moving> moving, StructureRequest request, Work work)
    {
        var restricted = moving.Where(m => work.Terms[m.From.Id].PlanIds.Count > 0).ToList();
        foreach (var one in restricted)
        {
            one.Note(
                "MembersOnlyDraft", $"Only some members may buy {one.From.NameEn}. The new product stays a draft until you choose who may buy it.", one.From.NameEn);
        }

        if (request.KeepLive && restricted.Count == 0 && moving.Exists(m => m.LiveBefore))
        {
            product.Activate();
        }
    }

    /// <summary>What the move means for the products it touches and for what is on sale.</summary>
    private static void Settle(StructureRequest request, Work work, List<ProductVariant> untouched)
    {
        foreach (var moving in work.Moving)
        {
            var live = Live(moving.Variant, moving.To!);
            if (live && !CatalogLifecycle.HasPrice(moving.Variant, moving.To!))
            {
                moving.Block("LiveVariantNeedsPrice", $"{moving.Variant.Sku} has no price, so it would sell for nothing.", moving.Variant.Sku);
            }

            if (live != moving.LiveBefore)
            {
                moving.Note(live ? "GoesLive" : "GoesOffline", live ? "Customers will be able to buy it." : "Customers won't be able to buy it until its product is published.");
            }
        }

        foreach (var source in work.Moving.Where(m => m.To!.Id != m.From.Id).Select(m => m.From).Distinct())
        {
            var parent = work.Parents[source.Id];
            if (untouched.Exists(v => v.ProductId == source.Id) || work.Moving.Exists(m => m.To!.Id == source.Id))
            {
                var used = work.Variants.Where(v => v.ProductId == source.Id).SelectMany(v => v.SelectedOptions).Select(o => o.OptionId).ToHashSet();
                var idle = work.Groups.GetValueOrDefault(source.Id, []).SelectMany(g => g.Options)
                    .Where(o => !used.Contains(o.Id) && work.Moving.Exists(m => m.From == source && m.OptionsBefore.Exists(b => b.Label == o.Label))).Select(o => o.Label).ToList();
                if (idle.Count > 0)
                {
                    var names = string.Join(", ", idle);
                    parent.Notes.Add(new("OptionsUnused", $"No variant uses these options any more: {names}.", [names]));
                }

                continue;
            }

            // Old links to it lead to where its variants went, as long as that is one place.
            var went = work.Moving.Where(m => m.From == source).Select(m => m.To!.Id).Distinct().ToList();
            source.SetMovedTo(went.Count == 1 ? went[0] : null);
            if (request.ArchiveEmptied && source.Status != ProductStatus.Archived)
            {
                source.Archive();
                parent.Notes.Add(new("Archived", "It has no variants left and is archived.", []));
            }
            else
            {
                parent.Notes.Add(new("LeftEmpty", "It has no variants left. It stays as it is.", []));
            }
        }

        foreach (var target in work.Moving.Select(m => m.To!).Distinct().Where(t => t.MovedToProductId is not null))
        {
            target.SetMovedTo(null);
        }
    }

    private static bool Live(ProductVariant variant, Product product) =>
        product.Status == ProductStatus.Active && variant.Status == ProductVariantStatus.Active && variant.IsVisible;

    // ---------- describing it ----------

    private static StructurePlan Describe(StructureRequest request, Work work)
    {
        var rows = work.Moving.Select(m =>
        {
            var groups = work.Groups.GetValueOrDefault(m.To!.Id, []);
            return new StructureRow(
                m.Variant.Id, m.Variant.Sku, m.Variant.Status.ToString(), m.From.Id, m.From.NameEn, m.To.NameEn,
                m.NameEnBefore, VariantContent.NameEn(m.Variant, m.To, groups), m.NameArBefore, VariantContent.NameAr(m.Variant, m.To, groups),
                m.PriceBefore, m.Variant.PriceOverride ?? m.To.Price, m.OptionsBefore, Views(m.Variant, groups), m.Kept, m.LiveBefore, Live(m.Variant, m.To), m.Blocked, m.Notes);
        }).ToList();
        var parents = work.Parents.Values.Select(p => new StructureParent(
            p.IsNew ? null : p.Product.Id, p.Product.NameEn, p.StatusBefore, p.Product.Status.ToString(), p.VariantsBefore,
            work.Variants.Count(v => v.ProductId == p.Product.Id), p.Blocked, p.Notes)).ToList();
        var shared = request.Target == StructureTarget.Separate ? null : work.Moving.FirstOrDefault()?.To;
        var choices = shared is null ? [] : work.Groups[shared.Id].OrderBy(g => g.SortOrder).Select(g => new StructureGroupView(
            g.Key, g.DisplayName, g.Options.OrderBy(o => o.SortOrder).Select(o => View(g, o)).ToList())).ToList();
        return new(work.Fingerprint, work.BlockedCount, rows, parents, choices);
    }

    private static List<StructureOptionView> Views(ProductVariant variant, IReadOnlyList<ProductOptionGroup> groups)
    {
        var byId = groups.ToDictionary(g => g.Id);
        return VariantContent.OrderedOptions(variant, groups).Select(o => View(byId[o.OptionGroupId], o)).ToList();
    }

    private static StructureOptionView View(ProductOptionGroup group, ProductOption option) => new(group.Key, group.DisplayName, option.Value, option.Label);
}
