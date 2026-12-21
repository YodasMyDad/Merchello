using Merchello.Core.Discounts.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Discounts.Mapping;

/// <summary>
/// EF Core mapping configuration for the Discount entity.
/// </summary>
public class DiscountDbMapping : IEntityTypeConfiguration<Discount>
{
    public void Configure(EntityTypeBuilder<Discount> builder)
    {
        builder.ToTable("merchelloDiscounts");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();

        // Basic Info
        builder.Property(x => x.Name)
            .IsRequired()
            .HasMaxLength(300);

        builder.Property(x => x.Description)
            .HasMaxLength(1000);

        builder.Property(x => x.ShowInFeed);

        builder.Property(x => x.FeedPromotionName)
            .HasMaxLength(300);

        builder.Property(x => x.Status)
            .IsRequired();
        builder.HasIndex(x => x.Status);

        // Type & Method
        builder.Property(x => x.Category)
            .IsRequired();

        builder.Property(x => x.Method)
            .IsRequired();

        builder.Property(x => x.StoreId).IsRequired(false);
        builder.HasIndex(x => x.StoreId);

        builder.Property(x => x.Code)
            .HasMaxLength(50);
        builder.HasIndex(x => x.Code)
            .IsUnique()
            .HasFilter("[Code] IS NOT NULL AND [StoreId] IS NULL")
            .HasDatabaseName("IX_merchelloDiscounts_Code_Global");
        builder.HasIndex(x => new { x.StoreId, x.Code })
            .IsUnique()
            .HasFilter("[Code] IS NOT NULL AND [StoreId] IS NOT NULL")
            .HasDatabaseName("IX_merchelloDiscounts_StoreId_Code");

        // Value
        builder.Property(x => x.ValueType)
            .IsRequired();

        builder.Property(x => x.Value)
            .HasPrecision(18, 4);

        // Scheduling (normalize UTC Kind on read so JSON always serializes with 'Z')
        builder.Property(x => x.StartsAt)
            .HasConversion(
                v => NormalizeToUtc(v),
                v => DateTime.SpecifyKind(v, DateTimeKind.Utc))
            .IsRequired();

        builder.Property(x => x.EndsAt)
            .HasConversion(
                v => v.HasValue ? NormalizeToUtc(v.Value) : (DateTime?)null,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : (DateTime?)null);

        builder.HasIndex(x => new { x.StartsAt, x.EndsAt });

        builder.Property(x => x.Timezone)
            .HasMaxLength(100);

        // Limits
        builder.Property(x => x.TotalUsageLimit);
        builder.Property(x => x.PerCustomerUsageLimit);
        builder.Property(x => x.PerOrderUsageLimit);
        builder.Property(x => x.MaxDiscountAmount)
            .HasPrecision(18, 4);
        builder.Property(x => x.FirstOrderOnly)
            .HasDefaultValue(false);

        // Requirements
        builder.Property(x => x.RequirementType)
            .IsRequired();

        builder.Property(x => x.RequirementValue)
            .HasPrecision(18, 4);

        // Combinations
        builder.Property(x => x.CanCombineWithProductDiscounts);
        builder.Property(x => x.CanCombineWithOrderDiscounts);
        builder.Property(x => x.CanCombineWithShippingDiscounts);

        // Priority
        builder.Property(x => x.Priority);

        // Audit (normalize UTC Kind on read)
        builder.Property(x => x.DateCreated)
            .HasConversion(
                v => NormalizeToUtc(v),
                v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
        builder.Property(x => x.DateUpdated)
            .HasConversion(
                v => NormalizeToUtc(v),
                v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
        builder.Property(x => x.CreatedBy);

        // JSON columns
        builder.Property(x => x.TargetRulesJson);
        builder.Property(x => x.EligibilityRulesJson);
        builder.Property(x => x.BuyXGetYConfigJson);
        builder.Property(x => x.FreeShippingConfigJson);
        builder.Property(x => x.RuleTreeJson);
        builder.Property(x => x.CurrencyValuesJson);
        builder.Property(x => x.TieredConfigJson);
        builder.Property(x => x.AllowedChannelsJson).HasMaxLength(1000);
        builder.Property(x => x.AllowedMarketIdsJson).HasMaxLength(2000);
        builder.Property(x => x.IsBulkCodePool).HasDefaultValue(false);
        builder.Property(x => x.RewardType).HasDefaultValue(DiscountRewardType.Standard);

        // Ignore computed properties
        builder.Ignore(x => x.TargetRules);
        builder.Ignore(x => x.EligibilityRules);
        builder.Ignore(x => x.BuyXGetYConfig);
        builder.Ignore(x => x.FreeShippingConfig);
        builder.Ignore(x => x.RuleTree);
        builder.Ignore(x => x.CurrencyValues);
        builder.Ignore(x => x.Tiers);
        builder.Ignore(x => x.AllowedChannels);
        builder.Ignore(x => x.AllowedMarketIds);
    }

    private static DateTime NormalizeToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}
