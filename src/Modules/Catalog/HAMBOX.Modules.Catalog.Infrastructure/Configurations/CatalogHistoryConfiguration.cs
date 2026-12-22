using HAMBOX.Modules.Catalog.Domain.BulkEdit;
using HAMBOX.Modules.Catalog.Domain.History;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HAMBOX.Modules.Catalog.Infrastructure.Configurations;

internal sealed class CatalogOperationConfiguration : IEntityTypeConfiguration<CatalogOperation>
{
    public void Configure(EntityTypeBuilder<CatalogOperation> builder)
    {
        builder.ToTable("CatalogOperations");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.Source).HasConversion<string>().HasMaxLength(20);
        builder.Property(x => x.Name).HasMaxLength(100);
        builder.Property(x => x.UserId).HasMaxLength(100);
        builder.Property(x => x.UserName).HasMaxLength(200);
        builder.Property(x => x.FileName).HasMaxLength(300);
        builder.HasIndex(x => x.OccurredOnUtc);
        builder.HasIndex(x => x.PackageJobId);
        builder.HasIndex(x => x.RestoredOperationId);
    }
}

internal sealed class CatalogChangeConfiguration : IEntityTypeConfiguration<CatalogChange>
{
    public void Configure(EntityTypeBuilder<CatalogChange> builder)
    {
        builder.ToTable("CatalogChanges");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.EntityType).HasMaxLength(60);
        builder.Property(x => x.EntityKey).HasMaxLength(80);
        builder.Property(x => x.Label).HasMaxLength(300);
        builder.Property(x => x.RootType).HasMaxLength(60);
        builder.Property(x => x.RootLabel).HasMaxLength(300);
        builder.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
        builder.HasOne<CatalogOperation>().WithMany().HasForeignKey(x => x.OperationId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(x => new { x.OperationId, x.Id });
        builder.HasIndex(x => new { x.RootId, x.Id });
    }
}

internal sealed class CatalogRestoreRunConfiguration : IEntityTypeConfiguration<CatalogRestoreRun>
{
    public void Configure(EntityTypeBuilder<CatalogRestoreRun> builder)
    {
        builder.ToTable("CatalogRestoreRuns");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(x => x.Error).HasMaxLength(2000);
        builder.Property(x => x.RequestedBy).HasMaxLength(100);
        builder.HasIndex(x => x.OperationId);
    }
}

internal sealed class CatalogBulkEditRunConfiguration : IEntityTypeConfiguration<CatalogBulkEditRun>
{
    public void Configure(EntityTypeBuilder<CatalogBulkEditRun> builder)
    {
        builder.ToTable("CatalogBulkEditRuns");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(x => x.Error).HasMaxLength(2000);
        builder.Property(x => x.RequestedBy).HasMaxLength(100);
        builder.Property(x => x.RequestedByName).HasMaxLength(200);
        builder.HasIndex(x => x.RequestedOnUtc);
    }
}
