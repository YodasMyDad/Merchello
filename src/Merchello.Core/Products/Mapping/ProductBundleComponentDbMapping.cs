using Merchello.Core.Products.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Products.Mapping;

public class ProductBundleComponentDbMapping : IEntityTypeConfiguration<ProductBundleComponent>
{
    public void Configure(EntityTypeBuilder<ProductBundleComponent> builder)
    {
        builder.ToTable("merchelloProductBundleComponents");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();

        builder.Property(x => x.Quantity).IsRequired().HasDefaultValue(1).ValueGeneratedNever();
        builder.Property(x => x.IsOptional).IsRequired().HasDefaultValue(false);
        builder.Property(x => x.PriceAdjustment).HasPrecision(18, 4);
        builder.Property(x => x.SortOrder).IsRequired().HasDefaultValue(0);

        builder.HasOne(x => x.BundleProduct)
            .WithMany(p => p.BundleComponents)
            .HasForeignKey(x => x.BundleProductId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(x => x.ComponentProduct)
            .WithMany()
            .HasForeignKey(x => x.ComponentProductId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(x => x.BundleProductId);
        builder.HasIndex(x => x.ComponentProductId);
        builder.HasIndex(x => new { x.BundleProductId, x.ComponentProductId }).IsUnique();
    }
}
