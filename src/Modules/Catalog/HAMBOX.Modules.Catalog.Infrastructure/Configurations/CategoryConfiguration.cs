using HAMBOX.Modules.Catalog.Domain.Categories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HAMBOX.Modules.Catalog.Infrastructure.Configurations;

/// <summary>
/// Configures the <see cref="Category"/> entity for Entity Framework Core.
/// </summary>
internal sealed class CategoryConfiguration : IEntityTypeConfiguration<Category>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<Category> builder)
    {
        builder.ToTable("Categories");

        // Primary key
        builder.HasKey(c => c.Id);

        // Properties
        builder.Property(c => c.NameAr)
            .IsRequired()
            .HasMaxLength(200);

        builder.Property(c => c.NameEn)
            .IsRequired()
            .HasMaxLength(200);

        builder.Property(c => c.Slug)
            .IsRequired()
            .HasMaxLength(200);

        builder.Property(c => c.IsActive)
            .IsRequired();

        builder.Property(c => c.ParentId);

        builder.Property(c => c.SortOrder)
            .IsRequired()
            .HasDefaultValue(0);

        builder.Property(c => c.DescriptionHtml)
            .HasColumnType("nvarchar(max)");

        builder.Property(c => c.ImageUrl)
            .HasMaxLength(500);

        builder.Property(c => c.IconUrl).HasMaxLength(500);
        builder.Property(c => c.IsDraft).HasDefaultValue(false);
        builder.Property(c => c.ShowWhenEmpty).HasDefaultValue(false);
        builder.Property(c => c.DescriptionAr).HasMaxLength(2000);

        builder.Property(c => c.ImageStorageKey)
            .HasMaxLength(500);

        builder.Property(c => c.EffectiveImageUrl)
            .HasMaxLength(500);

        builder.HasIndex(c => c.ParentId)
            .HasDatabaseName("IX_Categories_ParentId");

        // Audit properties (IAuditable)
        builder.Property(c => c.CreatedBy)
            .HasMaxLength(256);

        builder.Property(c => c.ModifiedBy)
            .HasMaxLength(256);

        // Soft delete properties (ISoftDeletable)
        builder.Property(c => c.IsDeleted)
            .IsRequired()
            .HasDefaultValue(false);

        builder.Property(c => c.DeletedOnUtc);

        // Base entity properties
        builder.Property(c => c.CreatedOnUtc)
            .IsRequired();

        builder.Property(c => c.ModifiedOnUtc);

        // Concurrency
        builder.Property<byte[]>("RowVersion")
            .IsRowVersion();

        // Indexes
        builder.HasIndex(c => c.Slug)
            .IsUnique()
            .HasDatabaseName("IX_Categories_Slug");

        builder.HasIndex(c => c.IsDeleted)
            .HasFilter("[IsDeleted] = 0")
            .HasDatabaseName("IX_Categories_IsDeleted");

        // Ignore domain events collection
        builder.Ignore(c => c.DomainEvents);
    }
}
