using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Shared.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.DraftOrders.Mapping;

public class DraftOrderLineItemDbMapping : IEntityTypeConfiguration<DraftOrderLineItem>
{
    public void Configure(EntityTypeBuilder<DraftOrderLineItem> builder)
    {
        builder.ToTable("merchelloDraftOrderLineItems");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();

        builder.Property(x => x.Sku).HasMaxLength(150);
        builder.Property(x => x.Name).IsRequired().HasMaxLength(500);
        builder.Property(x => x.UnitPrice).HasPrecision(18, 4);
        builder.Property(x => x.Cost).HasPrecision(18, 4);
        builder.Property(x => x.TaxRate).HasPrecision(18, 4);
        builder.Property(x => x.ExtendedData).ToJsonConversion(null);

        builder.HasIndex(x => x.DraftOrderId);
        builder.HasOne(x => x.DraftOrder)
            .WithMany(d => d.LineItems)
            .HasForeignKey(x => x.DraftOrderId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
