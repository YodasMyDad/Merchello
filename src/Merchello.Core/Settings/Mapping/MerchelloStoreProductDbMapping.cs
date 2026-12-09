using Merchello.Core.Settings.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Settings.Mapping;

public class MerchelloStoreProductDbMapping : IEntityTypeConfiguration<MerchelloStoreProduct>
{
    public void Configure(EntityTypeBuilder<MerchelloStoreProduct> builder)
    {
        builder.ToTable("merchelloStoreProducts");
        builder.HasKey(x => new { x.StoreId, x.ProductRootId });

        builder.Property(x => x.DateCreatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasOne(x => x.Store)
            .WithMany(s => s.StoreProducts)
            .HasForeignKey(x => x.StoreId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(x => x.ProductRoot)
            .WithMany()
            .HasForeignKey(x => x.ProductRootId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(x => x.ProductRootId);
    }
}
