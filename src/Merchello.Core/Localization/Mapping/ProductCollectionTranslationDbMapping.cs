using Merchello.Core.Localization.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Localization.Mapping;

public class ProductCollectionTranslationDbMapping : IEntityTypeConfiguration<ProductCollectionTranslation>
{
    public void Configure(EntityTypeBuilder<ProductCollectionTranslation> builder)
    {
        builder.ToTable("merchelloProductCollectionTranslations");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.Culture).IsRequired().HasMaxLength(20);
        builder.Property(x => x.Name).HasMaxLength(500);
        builder.Property(x => x.DateUpdatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasIndex(x => new { x.ProductCollectionId, x.Culture }).IsUnique();

        builder.HasOne(x => x.ProductCollection)
            .WithMany()
            .HasForeignKey(x => x.ProductCollectionId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
