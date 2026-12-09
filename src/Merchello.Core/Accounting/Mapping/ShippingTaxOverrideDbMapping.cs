using Merchello.Core.Accounting.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Accounting.Mapping;

public class ShippingTaxOverrideDbMapping : IEntityTypeConfiguration<ShippingTaxOverride>
{
    public void Configure(EntityTypeBuilder<ShippingTaxOverride> builder)
    {
        builder.ToTable("merchelloShippingTaxOverrides");

        builder.HasKey(x => x.Id);

        builder.Property(x => x.CountryCode)
            .IsRequired()
            .HasMaxLength(10);

        builder.Property(x => x.RegionCode)
            .HasColumnName("StateOrProvinceCode")
            .HasMaxLength(50);

        builder.HasOne(x => x.ShippingTaxGroup)
            .WithMany()
            .HasForeignKey(x => x.ShippingTaxGroupId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.Property(x => x.StoreId).IsRequired(false);
        builder.HasIndex(x => x.StoreId);

        // Paired store-aware filtered unique constraints for SQLite + SQL Server
        builder.HasIndex(x => new { x.CountryCode, x.RegionCode })
            .IsUnique()
            .HasFilter("[StoreId] IS NULL AND [StateOrProvinceCode] IS NOT NULL")
            .HasDatabaseName("IX_merchelloShippingTaxOverrides_Global_Country_State");

        builder.HasIndex(x => x.CountryCode)
            .IsUnique()
            .HasFilter("[StoreId] IS NULL AND [StateOrProvinceCode] IS NULL")
            .HasDatabaseName("IX_merchelloShippingTaxOverrides_Global_CountryOnly");

        builder.HasIndex(x => new { x.StoreId, x.CountryCode, x.RegionCode })
            .IsUnique()
            .HasFilter("[StoreId] IS NOT NULL AND [StateOrProvinceCode] IS NOT NULL")
            .HasDatabaseName("IX_merchelloShippingTaxOverrides_Store_Country_State");

        builder.HasIndex(x => new { x.StoreId, x.CountryCode })
            .IsUnique()
            .HasFilter("[StoreId] IS NOT NULL AND [StateOrProvinceCode] IS NULL")
            .HasDatabaseName("IX_merchelloShippingTaxOverrides_Store_CountryOnly");
    }
}
