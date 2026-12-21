using Merchello.Core.Subscriptions.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Subscriptions.Mapping;

public class SellingPlanGroupDbMapping : IEntityTypeConfiguration<SellingPlanGroup>
{
    public void Configure(EntityTypeBuilder<SellingPlanGroup> builder)
    {
        builder.ToTable("merchelloSellingPlanGroups");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();
        builder.Property(x => x.StoreId).IsRequired(false);
        builder.Property(x => x.Name).IsRequired().HasMaxLength(200);
        builder.Property(x => x.MerchantCode).HasMaxLength(100);
        builder.Property(x => x.Description).HasMaxLength(1000);
        builder.Property(x => x.AllowOneTimePurchase).HasDefaultValue(true);
        builder.Property(x => x.IsActive).HasDefaultValue(true);
        builder.Property(x => x.SortOrder).HasDefaultValue(0);

        builder.HasIndex(x => x.StoreId);
        builder.HasIndex(x => x.IsActive);

        // Paired filtered unique indexes for nullable StoreId + optional MerchantCode (SQLite + SQL Server parity)
        builder.HasIndex(x => x.MerchantCode)
            .IsUnique()
            .HasFilter("[StoreId] IS NULL AND [MerchantCode] IS NOT NULL")
            .HasDatabaseName("IX_merchelloSellingPlanGroups_MerchantCode_Global");
        builder.HasIndex(x => new { x.StoreId, x.MerchantCode })
            .IsUnique()
            .HasFilter("[StoreId] IS NOT NULL AND [MerchantCode] IS NOT NULL")
            .HasDatabaseName("IX_merchelloSellingPlanGroups_StoreId_MerchantCode");
    }
}
