using Merchello.Core.Markets.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Markets.Mapping;

public class MarketCountryDbMapping : IEntityTypeConfiguration<MarketCountry>
{
    public void Configure(EntityTypeBuilder<MarketCountry> builder)
    {
        builder.ToTable("merchelloMarketCountries");
        builder.HasKey(x => new { x.MarketId, x.CountryCode });

        builder.Property(x => x.CountryCode).IsRequired().HasMaxLength(2);
        builder.HasIndex(x => x.CountryCode);

        builder.HasOne(x => x.Market)
            .WithMany(m => m.Countries)
            .HasForeignKey(x => x.MarketId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
