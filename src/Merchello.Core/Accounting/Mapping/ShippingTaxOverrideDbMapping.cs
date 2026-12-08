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

        // Filtered unique constraints so both SQLite and SQL Server enforce uniqueness for both
        // state/region-level rows (RegionCode IS NOT NULL) and country-level rows (RegionCode IS NULL).
        builder.HasIndex(x => new { x.CountryCode, x.RegionCode })
            .IsUnique()
            .HasFilter("[StateOrProvinceCode] IS NOT NULL")
            .HasDatabaseName("IX_merchelloShippingTaxOverrides_CountryCode_StateOrProvinceCode");

        builder.HasIndex(x => x.CountryCode)
            .IsUnique()
            .HasFilter("[StateOrProvinceCode] IS NULL")
            .HasDatabaseName("IX_merchelloShippingTaxOverrides_CountryCode_CountryOnly");
    }
}
