using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Domain.Analytics;
using HAMBOX.Modules.Catalog.Domain.Categories;
using HAMBOX.Modules.Catalog.Domain.Collections;
using HAMBOX.Modules.Catalog.Domain.Drafts;
using HAMBOX.Modules.Catalog.Domain.Images;
using HAMBOX.Modules.Catalog.Domain.Instructions;
using HAMBOX.Modules.Catalog.Domain.Inventory;
using HAMBOX.Modules.Catalog.Domain.Packaging;
using HAMBOX.Modules.Catalog.Domain.Products;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.UnitTests.Catalog.Inventory.VariantLifecycle;

/// <summary>
/// Lightweight InMemory-backed <see cref="ICatalogDbContext"/> double for variant lifecycle tests
/// (usage inspection, cleanup, archive, permanent delete). Deliberately NOT the real
/// <c>CatalogDbContext</c> (Infrastructure) — <see cref="HAMBOX.Modules.Catalog.Infrastructure.Services.InventoryEngine"/>'s
/// <c>DeleteVariantPermanentlyAsync</c>/<c>CleanupVariantAsync</c> only open a real DB transaction
/// and take a raw-SQL row lock when <c>_db is CatalogDbContext</c>; using this double instead makes
/// them skip straight to the plain check/mutate/save path, which is exactly what a fast unit test
/// wants — the SQL Server-specific transaction/locking mechanism itself is not exercised here and
/// would need a real SQL Server integration test (this repo has no such infrastructure for
/// InventoryEngine today, consistent with the rest of its test suite).
/// </summary>
public sealed class TestCatalogDbContext(DbContextOptions<TestCatalogDbContext> options)
    : DbContext(options), ICatalogDbContext
{
    public DbSet<HAMBOX.Modules.Catalog.Domain.Inventory.VariantCategory> VariantCategories => Set<HAMBOX.Modules.Catalog.Domain.Inventory.VariantCategory>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.Inventory.VariantCollectionItem> VariantCollectionItems => Set<HAMBOX.Modules.Catalog.Domain.Inventory.VariantCollectionItem>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.Inventory.VariantFilter> VariantFilters => Set<HAMBOX.Modules.Catalog.Domain.Inventory.VariantFilter>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.Inventory.VariantFilterValue> VariantFilterValues => Set<HAMBOX.Modules.Catalog.Domain.Inventory.VariantFilterValue>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<ProductImage> ProductImages => Set<ProductImage>();
    public DbSet<ProductCategory> ProductCategories => Set<ProductCategory>();
    public DbSet<ProductCollection> ProductCollections => Set<ProductCollection>();
    public DbSet<ProductCollectionItem> ProductCollectionItems => Set<ProductCollectionItem>();
    public DbSet<ProductDraft> ProductDrafts => Set<ProductDraft>();
    public DbSet<ProductInstructions> ProductInstructions => Set<ProductInstructions>();
    public DbSet<ProductPlan> ProductPlans => Set<ProductPlan>();
    public DbSet<ProductOptionGroup> ProductOptionGroups => Set<ProductOptionGroup>();
    public DbSet<ProductOption> ProductOptions => Set<ProductOption>();
    public DbSet<OptionGroupTemplate> OptionGroupTemplates => Set<OptionGroupTemplate>();
    public DbSet<OptionGroupTemplateOption> OptionGroupTemplateOptions => Set<OptionGroupTemplateOption>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.History.CatalogOperation> CatalogOperations => Set<HAMBOX.Modules.Catalog.Domain.History.CatalogOperation>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.History.CatalogRestoreRun> CatalogRestoreRuns => Set<HAMBOX.Modules.Catalog.Domain.History.CatalogRestoreRun>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.BulkEdit.CatalogBulkEditRun> CatalogBulkEditRuns => Set<HAMBOX.Modules.Catalog.Domain.BulkEdit.CatalogBulkEditRun>();
    public DbSet<OptionDescriptionTemplate> OptionDescriptionTemplates => Set<OptionDescriptionTemplate>();
    public DbSet<ProductVariant> ProductVariants => Set<ProductVariant>();
    public DbSet<ProductVariantOption> ProductVariantOptions => Set<ProductVariantOption>();
    public DbSet<InventorySupplier> InventorySuppliers => Set<InventorySupplier>();
    public DbSet<InventoryBatch> InventoryBatches => Set<InventoryBatch>();
    public DbSet<DigitalInventoryCode> DigitalInventoryCodes => Set<DigitalInventoryCode>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.Navigation.StoreMenuItem> StoreMenuItems => Set<HAMBOX.Modules.Catalog.Domain.Navigation.StoreMenuItem>();
    public DbSet<InventoryReservation> InventoryReservations => Set<InventoryReservation>();
    public DbSet<InventoryAuditLog> InventoryAuditLogs => Set<InventoryAuditLog>();
    public DbSet<DeletedInventoryCode> DeletedInventoryCodes => Set<DeletedInventoryCode>();
    public DbSet<CategoryFacetSetting> CategoryFacetSettings => Set<CategoryFacetSetting>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.Filters.FilterDefinition> FilterDefinitions => Set<HAMBOX.Modules.Catalog.Domain.Filters.FilterDefinition>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.Filters.FilterValue> FilterValues => Set<HAMBOX.Modules.Catalog.Domain.Filters.FilterValue>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.Filters.ProductFilterValue> ProductFilterValues => Set<HAMBOX.Modules.Catalog.Domain.Filters.ProductFilterValue>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.Filters.FilterImportLog> FilterImportLogs => Set<HAMBOX.Modules.Catalog.Domain.Filters.FilterImportLog>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.Filters.FilterListHistory> FilterListHistories => Set<HAMBOX.Modules.Catalog.Domain.Filters.FilterListHistory>();
    public DbSet<SearchQueryLog> SearchQueryLogs => Set<SearchQueryLog>();
    public DbSet<ProductViewEvent> ProductViewEvents => Set<ProductViewEvent>();
    public DbSet<CatalogPackageJob> CatalogPackageJobs => Set<CatalogPackageJob>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<HAMBOX.Modules.Catalog.Domain.Inventory.VariantCategory>().HasKey(x => new { x.VariantId, x.CategoryId });
        modelBuilder.Entity<HAMBOX.Modules.Catalog.Domain.Inventory.VariantCollectionItem>().HasKey(x => new { x.VariantId, x.CollectionId });
        modelBuilder.Entity<HAMBOX.Modules.Catalog.Domain.Inventory.VariantFilter>().HasKey(x => new { x.VariantId, x.FilterId });
        modelBuilder.Entity<HAMBOX.Modules.Catalog.Domain.Inventory.VariantFilterValue>().HasKey(x => new { x.VariantId, x.FilterValueId });

        modelBuilder.Entity<Category>().HasKey(c => c.Id);
        modelBuilder.Entity<Product>().HasKey(p => p.Id);
        modelBuilder.Entity<ProductOptionGroup>().HasKey(g => g.Id);
        modelBuilder.Entity<ProductOptionGroup>().HasMany(g => g.Options).WithOne().HasForeignKey(o => o.OptionGroupId);
        modelBuilder.Entity<ProductOptionGroup>().Navigation(g => g.Options).HasField("_options");
        modelBuilder.Entity<ProductOption>().HasKey(o => o.Id);
        modelBuilder.Entity<OptionGroupTemplate>().HasKey(t => t.Id);
        modelBuilder.Entity<OptionGroupTemplate>().HasMany(t => t.Options).WithOne().HasForeignKey(o => o.TemplateId);
        modelBuilder.Entity<OptionGroupTemplate>().Navigation(t => t.Options).HasField("_options");
        modelBuilder.Entity<OptionGroupTemplateOption>().HasKey(o => o.Id);
        modelBuilder.Entity<OptionDescriptionTemplate>().HasKey(t => t.Id);
        modelBuilder.Entity<ProductVariant>().HasKey(v => v.Id);
        // Required, as in InventoryConfigurations: a filter taken off a variant is deleted.
        modelBuilder.Entity<ProductVariant>().HasMany(v => v.Filters).WithOne().HasForeignKey(f => f.VariantId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ProductVariant>().Navigation(v => v.Filters).HasField("_filters");
        modelBuilder.Entity<ProductVariant>().HasMany(v => v.FilterValues).WithOne().HasForeignKey(f => f.VariantId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ProductVariant>().Navigation(v => v.FilterValues).HasField("_filterValues");
        // Real composite key (matches InventoryConfigurations) — EF's convention can't infer this.
        modelBuilder.Entity<ProductVariantOption>().HasKey(vo => new { vo.VariantId, vo.OptionId });
        modelBuilder.Entity<InventorySupplier>().HasKey(s => s.Id);
        modelBuilder.Entity<InventoryBatch>().HasKey(b => b.Id);
        modelBuilder.Entity<DigitalInventoryCode>().HasKey(c => c.Id);
        modelBuilder.Entity<InventoryReservation>().HasKey(r => r.Id);
        modelBuilder.Entity<InventoryAuditLog>().HasKey(a => a.Id);
    }
}
