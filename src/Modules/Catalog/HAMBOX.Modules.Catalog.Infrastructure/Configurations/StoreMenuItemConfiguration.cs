using HAMBOX.Modules.Catalog.Domain.Navigation;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HAMBOX.Modules.Catalog.Infrastructure.Configurations;

internal sealed class StoreMenuItemConfiguration : IEntityTypeConfiguration<StoreMenuItem>
{
    public void Configure(EntityTypeBuilder<StoreMenuItem> builder)
    {
        builder.ToTable("StoreMenuItems");
        builder.HasKey(i => i.Id);
        builder.Property(i => i.Id).ValueGeneratedNever();
        builder.Property(i => i.Tab).IsRequired().HasMaxLength(20);
        builder.Property(i => i.Kind).HasConversion<string>().HasMaxLength(20);
        builder.Property(i => i.LabelEn).HasMaxLength(120);
        builder.Property(i => i.LabelAr).HasMaxLength(120);
        builder.Property(i => i.TextEn).HasMaxLength(300);
        builder.Property(i => i.TextAr).HasMaxLength(300);
        builder.Property(i => i.ImageUrl).HasMaxLength(500);
        builder.Property(i => i.BackgroundColor).HasMaxLength(9);
        builder.Property(i => i.TextColor).HasMaxLength(9);
        builder.Property(i => i.Url).HasMaxLength(1000);
        builder.Property(i => i.OpensTab).HasMaxLength(20);
        builder.Property(i => i.FilterKey).HasMaxLength(80);
        builder.HasIndex(i => new { i.Tab, i.ParentId, i.SortOrder });
    }
}
