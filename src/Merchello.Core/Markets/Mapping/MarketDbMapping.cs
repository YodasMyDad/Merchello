using Merchello.Core.Markets.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Markets.Mapping;

public class MarketDbMapping : IEntityTypeConfiguration<Market>
{
    public void Configure(EntityTypeBuilder<Market> builder)
    {
        builder.ToTable("merchelloMarkets");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.StoreId).IsRequired(false);
        builder.HasIndex(x => x.StoreId);

        builder.Property(x => x.Name).IsRequired().HasMaxLength(200);
        builder.Property(x => x.Alias).IsRequired().HasMaxLength(100);

        builder.HasIndex(x => x.Alias)
            .IsUnique()
            .HasFilter("[StoreId] IS NULL")
            .HasDatabaseName("IX_merchelloMarkets_Alias_Global");

        builder.HasIndex(x => new { x.StoreId, x.Alias })
            .IsUnique()
            .HasFilter("[StoreId] IS NOT NULL")
            .HasDatabaseName("IX_merchelloMarkets_StoreId_Alias");

        builder.Property(x => x.CurrencyCode).IsRequired().HasMaxLength(3).HasDefaultValue("USD");
        builder.Property(x => x.DefaultCulture).HasMaxLength(20);
        builder.Property(x => x.PercentageAdjustment).HasPrecision(18, 4).HasDefaultValue(0m);
        builder.Property(x => x.RoundingRule).HasDefaultValue(MarketRoundingRule.None);
        builder.Property(x => x.IsDefault).HasDefaultValue(false);
        builder.Property(x => x.IsActive).HasDefaultValue(true).ValueGeneratedNever();
        builder.Property(x => x.SortOrder).HasDefaultValue(0);

        builder.Property(x => x.DateCreatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
        builder.Property(x => x.DateUpdatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasIndex(x => new { x.IsActive, x.SortOrder });
    }
}
