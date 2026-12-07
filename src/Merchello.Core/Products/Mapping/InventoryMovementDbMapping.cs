using Merchello.Core.Products.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Products.Mapping;

public class InventoryMovementDbMapping : IEntityTypeConfiguration<InventoryMovement>
{
    public void Configure(EntityTypeBuilder<InventoryMovement> builder)
    {
        builder.ToTable("merchelloInventoryMovements");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();

        builder.Property(x => x.ProductId).IsRequired();
        builder.Property(x => x.WarehouseId).IsRequired();
        builder.Property(x => x.MovementType).IsRequired();
        builder.Property(x => x.QuantityDelta).IsRequired();
        builder.Property(x => x.ReservedDelta).IsRequired();
        builder.Property(x => x.StockBefore).IsRequired();
        builder.Property(x => x.StockAfter).IsRequired();
        builder.Property(x => x.ReservedBefore).IsRequired();
        builder.Property(x => x.ReservedAfter).IsRequired();
        builder.Property(x => x.Reason).HasMaxLength(500);
        builder.Property(x => x.ReferenceType).HasMaxLength(50);
        builder.Property(x => x.ActorName).HasMaxLength(200);
        builder.Property(x => x.DateCreatedUtc).IsRequired();

        builder.HasOne(x => x.Product)
            .WithMany()
            .HasForeignKey(x => x.ProductId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(x => x.Warehouse)
            .WithMany()
            .HasForeignKey(x => x.WarehouseId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(x => new { x.WarehouseId, x.DateCreatedUtc });
        builder.HasIndex(x => new { x.ProductId, x.WarehouseId, x.DateCreatedUtc });
        builder.HasIndex(x => x.ReferenceId)
            .HasFilter("[ReferenceId] IS NOT NULL");
    }
}
