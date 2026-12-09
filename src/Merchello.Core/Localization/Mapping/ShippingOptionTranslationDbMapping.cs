using Merchello.Core.Localization.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Localization.Mapping;

public class ShippingOptionTranslationDbMapping : IEntityTypeConfiguration<ShippingOptionTranslation>
{
    public void Configure(EntityTypeBuilder<ShippingOptionTranslation> builder)
    {
        builder.ToTable("merchelloShippingOptionTranslations");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.Culture).IsRequired().HasMaxLength(20);
        builder.Property(x => x.Name).HasMaxLength(350);
        builder.Property(x => x.DateUpdatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasIndex(x => new { x.ShippingOptionId, x.Culture }).IsUnique();

        builder.HasOne(x => x.ShippingOption)
            .WithMany()
            .HasForeignKey(x => x.ShippingOptionId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
