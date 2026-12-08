using Merchello.Core.Localization.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Localization.Mapping;

public class ProductFilterTranslationDbMapping : IEntityTypeConfiguration<ProductFilterTranslation>
{
    public void Configure(EntityTypeBuilder<ProductFilterTranslation> builder)
    {
        builder.ToTable("merchelloProductFilterTranslations");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.Culture).IsRequired().HasMaxLength(20);
        builder.Property(x => x.Name).HasMaxLength(200);
        builder.Property(x => x.DateUpdatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasIndex(x => new { x.ProductFilterId, x.Culture }).IsUnique();

        builder.HasOne(x => x.ProductFilter)
            .WithMany()
            .HasForeignKey(x => x.ProductFilterId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
