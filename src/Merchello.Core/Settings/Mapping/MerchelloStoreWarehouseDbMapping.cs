using Merchello.Core.Settings.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Settings.Mapping;

public class MerchelloStoreWarehouseDbMapping : IEntityTypeConfiguration<MerchelloStoreWarehouse>
{
    public void Configure(EntityTypeBuilder<MerchelloStoreWarehouse> builder)
    {
        builder.ToTable("merchelloStoreWarehouses");
        builder.HasKey(x => new { x.StoreId, x.WarehouseId });

        builder.Property(x => x.SortOrder).HasDefaultValue(0);
        builder.Property(x => x.DateCreatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasOne(x => x.Store)
            .WithMany(s => s.StoreWarehouses)
            .HasForeignKey(x => x.StoreId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(x => x.Warehouse)
            .WithMany()
            .HasForeignKey(x => x.WarehouseId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(x => x.WarehouseId);
    }
}
