using Merchello.Core.Localization.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Localization.Mapping;

public class ProductOptionTranslationDbMapping : IEntityTypeConfiguration<ProductOptionTranslation>
{
    public void Configure(EntityTypeBuilder<ProductOptionTranslation> builder)
    {
        builder.ToTable("merchelloProductOptionTranslations");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.Culture).IsRequired().HasMaxLength(20);
        builder.Property(x => x.Name).HasMaxLength(200);
        builder.Property(x => x.DateUpdatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasIndex(x => new { x.ProductOptionId, x.Culture }).IsUnique();
        builder.HasIndex(x => x.ProductRootId);

        builder.HasOne(x => x.ProductRoot)
            .WithMany()
            .HasForeignKey(x => x.ProductRootId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
