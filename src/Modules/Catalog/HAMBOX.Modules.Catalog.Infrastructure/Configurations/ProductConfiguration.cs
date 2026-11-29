using HAMBOX.Modules.Catalog.Domain.Products;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HAMBOX.Modules.Catalog.Infrastructure.Configurations;

/// <summary>
/// Configures the <see cref="Product"/> entity for Entity Framework Core.
/// </summary>
internal sealed class ProductConfiguration : IEntityTypeConfiguration<Product>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<Product> builder)
    {
        builder.ToTable("Products");

        // Primary key
        builder.HasKey(p => p.Id);

        // Properties
        builder.Property(p => p.NameAr)
            .IsRequired()
            .HasMaxLength(200);

        builder.Property(p => p.NameEn)
            .IsRequired()
            .HasMaxLength(200);

        builder.Property(p => p.DescriptionAr)
            .IsRequired();

        builder.Property(p => p.DescriptionEn)
            .IsRequired();

        builder.Property(p => p.Price)
            .IsRequired()
            .HasColumnType("decimal(18,2)");

        builder.Property(p => p.Status)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(20);

        builder.Property(p => p.CategoryId)
            .IsRequired();

        builder.Property(p => p.PublicReleaseOnUtc);

        builder.Property(p => p.StockQuantity)
            .IsRequired()
            .HasDefaultValue(100);

        builder.Property(p => p.ReservedQuantity)
            .IsRequired()
            .HasDefaultValue(0);

        builder.Ignore(p => p.AvailableStock);

        // Audit properties (IAuditable)
        builder.Property(p => p.CreatedBy)
            .HasMaxLength(256);

        builder.Property(p => p.ModifiedBy)
            .HasMaxLength(256);

        builder.Property(p => p.LastEditedByUserId)
            .HasMaxLength(450);

        builder.Property(p => p.LastEditedByName)
            .HasMaxLength(200);

        // Soft delete properties (ISoftDeletable)
        builder.Property(p => p.IsDeleted)
            .IsRequired()
            .HasDefaultValue(false);

        builder.Property(p => p.DeletedOnUtc);

        builder.Property(p => p.PendingMergeIntoProductId);

        builder.Property(p => p.IsFavorite)
            .IsRequired()
            .HasDefaultValue(false);

        builder.Property(p => p.BadgeTextEn).HasMaxLength(60);
        builder.Property(p => p.BadgeTextAr).HasMaxLength(60);
        builder.Property(p => p.BadgeColor).HasMaxLength(7);
        builder.Property(p => p.UsageInstructionsHtml);
        builder.Property(p => p.IsParentProduct).HasDefaultValue(false);
        builder.Property(p => p.ParentSku).HasMaxLength(100);
        builder.Property(p => p.SortOrder).HasDefaultValue(0);
        builder.Property(p => p.AdditionalDescriptionEn).HasMaxLength(4000);
        builder.Property(p => p.AdditionalDescriptionAr).HasMaxLength(4000);

        builder.Property(p => p.MaxQuantityPerOrder);
        builder.Property(p => p.MaxQuantityPerUserPerDay);
        builder.Property(p => p.ExemptMembersFromPurchaseLimits).HasDefaultValue(false);
        builder.Property(p => p.RequiresManualReview)
            .IsRequired()
            .HasDefaultValue(false);

        // Base entity properties
        builder.Property(p => p.CreatedOnUtc)
            .IsRequired();

        builder.Property(p => p.ModifiedOnUtc);

        // Concurrency
        builder.Property<byte[]>("RowVersion")
            .IsRowVersion();

        // Relationships
        builder.HasOne<HAMBOX.Modules.Catalog.Domain.Categories.Category>()
            .WithMany()
            .HasForeignKey(p => p.CategoryId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasMany(p => p.Images)
            .WithOne()
            .HasForeignKey(i => i.ProductId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasMany(p => p.AdditionalCategories)
            .WithOne()
            .HasForeignKey(pc => pc.ProductId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasMany(p => p.Collections)
            .WithOne()
            .HasForeignKey(pc => pc.ProductId)
            .OnDelete(DeleteBehavior.Cascade);

        // ClientSetNull (not SetNull): SQL Server refuses a self-referencing FK's ON DELETE SET
        // NULL here ("may cause cycles or multiple cascade paths") because of the other
        // Products-referencing FKs below — the DB constraint is NO ACTION and EF nulls this out
        // in memory instead when a target product is deleted.
        builder.HasOne<Product>()
            .WithMany()
            .HasForeignKey(p => p.PendingMergeIntoProductId)
            .OnDelete(DeleteBehavior.ClientSetNull);

        // Metadata for encapsulated collections
        builder.Metadata.FindNavigation(nameof(Product.Images))!
            .SetPropertyAccessMode(PropertyAccessMode.Field);

        builder.Metadata.FindNavigation(nameof(Product.AdditionalCategories))!
            .SetPropertyAccessMode(PropertyAccessMode.Field);

        builder.Metadata.FindNavigation(nameof(Product.Collections))!
            .SetPropertyAccessMode(PropertyAccessMode.Field);

        // Indexes
        builder.HasIndex(p => p.Status)
            .HasDatabaseName("IX_Products_Status");

        builder.HasIndex(p => p.CategoryId)
            .HasDatabaseName("IX_Products_CategoryId");

        builder.HasIndex(p => p.IsDeleted)
            .HasFilter("[IsDeleted] = 0")
            .HasDatabaseName("IX_Products_IsDeleted");

        builder.HasIndex(p => p.PendingMergeIntoProductId)
            .HasDatabaseName("IX_Products_PendingMergeIntoProductId");

        builder.HasIndex(p => p.ParentSku)
            .IsUnique()
            .HasFilter("[ParentSku] IS NOT NULL")
            .HasDatabaseName("IX_Products_ParentSku");

        // Ignore domain events collection
        builder.Ignore(p => p.DomainEvents);
    }
}
