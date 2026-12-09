using Merchello.Core.Markets.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Markets.Mapping;

public class PriceListEntryDbMapping : IEntityTypeConfiguration<PriceListEntry>
{
    public void Configure(EntityTypeBuilder<PriceListEntry> builder)
    {
        builder.ToTable("merchelloPriceListEntries");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.CurrencyCode).IsRequired().HasMaxLength(3);
        builder.Property(x => x.Price).HasPrecision(18, 4);
        builder.Property(x => x.CompareAtPrice).HasPrecision(18, 4);
        builder.Property(x => x.MinQuantity).HasDefaultValue(1).ValueGeneratedNever();

        builder.HasIndex(x => new { x.PriceListId, x.ProductId, x.CurrencyCode, x.MinQuantity })
            .IsUnique()
            .HasDatabaseName("IX_merchelloPriceListEntries_List_Product_Currency_MinQty");

        builder.HasIndex(x => new { x.ProductId, x.CurrencyCode });

        builder.HasOne(x => x.PriceList)
            .WithMany(pl => pl.Entries)
            .HasForeignKey(x => x.PriceListId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
