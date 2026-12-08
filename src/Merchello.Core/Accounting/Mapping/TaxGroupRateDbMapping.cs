using Merchello.Core.Accounting.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Accounting.Mapping;

public class TaxGroupRateDbMapping : IEntityTypeConfiguration<TaxGroupRate>
{
    public void Configure(EntityTypeBuilder<TaxGroupRate> builder)
    {
        builder.ToTable("merchelloTaxGroupRates");

        builder.HasKey(x => x.Id);

        builder.Property(x => x.CountryCode)
            .IsRequired()
            .HasMaxLength(10);

        builder.Property(x => x.RegionCode)
            .HasColumnName("StateOrProvinceCode")
            .HasMaxLength(50);

        builder.Property(x => x.TaxPercentage)
            .HasPrecision(5, 2);

        builder.HasOne(x => x.TaxGroup)
            .WithMany(tg => tg.Rates)
            .HasForeignKey(x => x.TaxGroupId)
            .OnDelete(DeleteBehavior.Cascade);

        // Filtered unique constraints so both SQLite and SQL Server enforce uniqueness for both
        // state/region-level rows (RegionCode IS NOT NULL) and country-level rows (RegionCode IS NULL).
        builder.HasIndex(x => new { x.TaxGroupId, x.CountryCode, x.RegionCode })
            .IsUnique()
            .HasFilter("[StateOrProvinceCode] IS NOT NULL")
            .HasDatabaseName("IX_merchelloTaxGroupRates_TaxGroupId_CountryCode_StateOrProvinceCode");

        builder.HasIndex(x => new { x.TaxGroupId, x.CountryCode })
            .IsUnique()
            .HasFilter("[StateOrProvinceCode] IS NULL")
            .HasDatabaseName("IX_merchelloTaxGroupRates_TaxGroupId_CountryCode_CountryOnly");
    }
}
