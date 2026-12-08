using Merchello.Core.Discounts.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Discounts.Mapping;

public class DiscountCouponCodeDbMapping : IEntityTypeConfiguration<DiscountCouponCode>
{
    public void Configure(EntityTypeBuilder<DiscountCouponCode> builder)
    {
        builder.ToTable("merchelloDiscountCouponCodes");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();

        builder.Property(x => x.Code).IsRequired().HasMaxLength(64);
        builder.HasIndex(x => x.Code).IsUnique();

        builder.Property(x => x.BatchName).HasMaxLength(100);
        builder.Property(x => x.MaxRedemptions).HasDefaultValue(1);
        builder.Property(x => x.RedemptionCount).HasDefaultValue(0);
        builder.Property(x => x.IsRevoked).HasDefaultValue(false);

        builder.HasIndex(x => x.DiscountId);
        builder.HasIndex(x => new { x.DiscountId, x.IsRevoked });

        builder.HasOne(x => x.Discount)
            .WithMany()
            .HasForeignKey(x => x.DiscountId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
