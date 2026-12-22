using HAMBOX.Application.Abstractions;
using HAMBOX.Domain.Entities;
using HAMBOX.Infrastructure.Persistence.Conversions;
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

namespace HAMBOX.Modules.Catalog.Infrastructure.Persistence;

/// <summary>
/// Represents the Entity Framework Core database context for the Catalog module.
/// </summary>
public sealed class CatalogDbContext(DbContextOptions<CatalogDbContext> options, ICodeProtector codeProtector)
    : DbContext(options), ICatalogDbContext
{
    /// <summary>
    /// Gets or sets the categories table.
    /// </summary>
    public DbSet<Category> Categories => Set<Category>();

    /// <summary>
    /// Gets or sets the products table.
    /// </summary>
    public DbSet<Product> Products => Set<Product>();

    /// <summary>
    /// Gets or sets the product images table.
    /// </summary>
    public DbSet<ProductImage> ProductImages => Set<ProductImage>();

    /// <summary>
    /// Gets or sets the product additional-category assignments table.
    /// </summary>
    public DbSet<ProductCategory> ProductCategories => Set<ProductCategory>();

    /// <summary>
    /// Gets or sets the collections table (internal, owner-only product organization).
    /// </summary>
    public DbSet<ProductCollection> ProductCollections => Set<ProductCollection>();

    /// <summary>
    /// Gets or sets the product-collection assignments table.
    /// </summary>
    public DbSet<ProductCollectionItem> ProductCollectionItems => Set<ProductCollectionItem>();

    /// <summary>
    /// Gets or sets the product drafts table.
    /// </summary>
    public DbSet<ProductDraft> ProductDrafts => Set<ProductDraft>();

    /// <summary>
    /// Gets or sets the product instructions table.
    /// </summary>
    public DbSet<ProductInstructions> ProductInstructions => Set<ProductInstructions>();

    public DbSet<HAMBOX.Modules.Catalog.Domain.Navigation.StoreMenuItem> StoreMenuItems => Set<HAMBOX.Modules.Catalog.Domain.Navigation.StoreMenuItem>();

    public DbSet<ProductPlan> ProductPlans => Set<ProductPlan>();
    public DbSet<ProductOptionGroup> ProductOptionGroups => Set<ProductOptionGroup>();
    public DbSet<ProductOption> ProductOptions => Set<ProductOption>();
    public DbSet<OptionGroupTemplate> OptionGroupTemplates => Set<OptionGroupTemplate>();
    public DbSet<OptionGroupTemplateOption> OptionGroupTemplateOptions => Set<OptionGroupTemplateOption>();
    public DbSet<OptionDescriptionTemplate> OptionDescriptionTemplates => Set<OptionDescriptionTemplate>();
    public DbSet<ProductVariant> ProductVariants => Set<ProductVariant>();
    public DbSet<ProductVariantOption> ProductVariantOptions => Set<ProductVariantOption>();
    public DbSet<VariantCategory> VariantCategories => Set<VariantCategory>();
    public DbSet<VariantCollectionItem> VariantCollectionItems => Set<VariantCollectionItem>();
    public DbSet<VariantFilter> VariantFilters => Set<VariantFilter>();
    public DbSet<VariantFilterValue> VariantFilterValues => Set<VariantFilterValue>();
    public DbSet<InventorySupplier> InventorySuppliers => Set<InventorySupplier>();
    public DbSet<InventoryBatch> InventoryBatches => Set<InventoryBatch>();
    public DbSet<DigitalInventoryCode> DigitalInventoryCodes => Set<DigitalInventoryCode>();
    public DbSet<DeletedInventoryCode> DeletedInventoryCodes => Set<DeletedInventoryCode>();
    public DbSet<CategoryFacetSetting> CategoryFacetSettings => Set<CategoryFacetSetting>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.Filters.FilterDefinition> FilterDefinitions => Set<HAMBOX.Modules.Catalog.Domain.Filters.FilterDefinition>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.Filters.FilterValue> FilterValues => Set<HAMBOX.Modules.Catalog.Domain.Filters.FilterValue>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.Filters.ProductFilterValue> ProductFilterValues => Set<HAMBOX.Modules.Catalog.Domain.Filters.ProductFilterValue>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.Filters.FilterImportLog> FilterImportLogs => Set<HAMBOX.Modules.Catalog.Domain.Filters.FilterImportLog>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.Filters.FilterListHistory> FilterListHistories => Set<HAMBOX.Modules.Catalog.Domain.Filters.FilterListHistory>();
    public DbSet<InventoryReservation> InventoryReservations => Set<InventoryReservation>();
    public DbSet<InventoryAuditLog> InventoryAuditLogs => Set<InventoryAuditLog>();
    public DbSet<SearchQueryLog> SearchQueryLogs => Set<SearchQueryLog>();
    public DbSet<ProductViewEvent> ProductViewEvents => Set<ProductViewEvent>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.History.CatalogOperation> CatalogOperations => Set<HAMBOX.Modules.Catalog.Domain.History.CatalogOperation>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.History.CatalogChange> CatalogChanges => Set<HAMBOX.Modules.Catalog.Domain.History.CatalogChange>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.History.CatalogRestoreRun> CatalogRestoreRuns => Set<HAMBOX.Modules.Catalog.Domain.History.CatalogRestoreRun>();
    public DbSet<HAMBOX.Modules.Catalog.Domain.BulkEdit.CatalogBulkEditRun> CatalogBulkEditRuns => Set<HAMBOX.Modules.Catalog.Domain.BulkEdit.CatalogBulkEditRun>();
    public DbSet<CatalogPackageJob> CatalogPackageJobs => Set<CatalogPackageJob>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.HasDefaultSchema("catalog");

        modelBuilder.ApplyConfigurationsFromAssembly(typeof(CatalogDbContext).Assembly);

        ApplyGlobalQueryFilters(modelBuilder);
        ApplyCodeEncryption(modelBuilder);
    }

    /// <summary>
    /// Encrypts digital inventory codes/serials/pins at rest. Storage is ciphertext only; the
    /// application layer keeps reading/writing plaintext, since EF applies the conversion transparently.
    /// </summary>
    private void ApplyCodeEncryption(ModelBuilder modelBuilder)
    {
        // Cast to the non-generic base so the same converter instance applies to both the
        // non-nullable DigitalCode and the nullable SerialNumber/Pin properties without a
        // nullable-annotation mismatch against EF's generic HasConversion<TProvider> overload.
        Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter converter =
            new EncryptedStringConverter(codeProtector);

        modelBuilder.Entity<DigitalInventoryCode>().Property(c => c.DigitalCode)
            .HasConversion(converter)
            .HasMaxLength(2000);
        modelBuilder.Entity<DigitalInventoryCode>().Property(c => c.SerialNumber)
            .HasConversion(converter)
            .HasMaxLength(2000);
        modelBuilder.Entity<DigitalInventoryCode>().Property(c => c.Pin)
            .HasConversion(converter)
            .HasMaxLength(2000);

        // The deleted-code archive holds the same secrets, so it is encrypted at rest the same way.
        modelBuilder.Entity<DeletedInventoryCode>().Property(c => c.DigitalCode)
            .HasConversion(converter)
            .HasMaxLength(2000);
        modelBuilder.Entity<DeletedInventoryCode>().Property(c => c.SerialNumber)
            .HasConversion(converter)
            .HasMaxLength(2000);
        modelBuilder.Entity<DeletedInventoryCode>().Property(c => c.Pin)
            .HasConversion(converter)
            .HasMaxLength(2000);
    }

    /// <summary>
    /// Applies global query filters for soft-deletable entities.
    /// </summary>
    private static void ApplyGlobalQueryFilters(ModelBuilder modelBuilder)
    {
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            if (!typeof(ISoftDeletable).IsAssignableFrom(entityType.ClrType))
            {
                continue;
            }

            var parameter = System.Linq.Expressions.Expression.Parameter(entityType.ClrType, "e");
            var property = System.Linq.Expressions.Expression.Property(parameter, nameof(ISoftDeletable.IsDeleted));
            var condition = System.Linq.Expressions.Expression.Equal(
                property,
                System.Linq.Expressions.Expression.Constant(false));
            var lambda = System.Linq.Expressions.Expression.Lambda(condition, parameter);

            modelBuilder.Entity(entityType.ClrType).HasQueryFilter(lambda);
        }
    }
}
