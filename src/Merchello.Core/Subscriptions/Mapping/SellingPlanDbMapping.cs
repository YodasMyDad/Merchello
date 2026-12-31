using Merchello.Core.Subscriptions.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Subscriptions.Mapping;

public class SellingPlanDbMapping : IEntityTypeConfiguration<SellingPlan>
{
    public void Configure(EntityTypeBuilder<SellingPlan> builder)
    {
        builder.ToTable("merchelloSellingPlans");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();
        builder.Property(x => x.Name).IsRequired().HasMaxLength(200);
        builder.Property(x => x.Description).HasMaxLength(500);
        builder.Property(x => x.BillingIntervalCount).HasDefaultValue(1);
        builder.Property(x => x.PricingAdjustmentType).HasDefaultValue(SellingPlanDiscountType.None);
        builder.Property(x => x.PricingAdjustmentValue).HasPrecision(18, 4).HasDefaultValue(0m);
        builder.Property(x => x.TrialDays).IsRequired(false);
        builder.Property(x => x.IsZeroUpfrontTrial).HasDefaultValue(false);
        builder.Property(x => x.StripePriceId).HasMaxLength(200);
        builder.Property(x => x.PayPalPlanId).HasMaxLength(200);
        builder.Property(x => x.BraintreePlanId).HasMaxLength(200);
        builder.Property(x => x.FreeRenewalShipping).HasDefaultValue(false);
        builder.Property(x => x.IsActive).HasDefaultValue(true);
        builder.Property(x => x.SortOrder).HasDefaultValue(0);

        builder.HasOne(x => x.SellingPlanGroup)
            .WithMany(g => g.SellingPlans)
            .HasForeignKey(x => x.SellingPlanGroupId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(x => x.SellingPlanGroupId);
        builder.HasIndex(x => x.IsActive);
    }
}
