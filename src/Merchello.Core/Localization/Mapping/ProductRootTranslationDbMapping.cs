using Merchello.Core.Localization.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Localization.Mapping;

public class ProductRootTranslationDbMapping : IEntityTypeConfiguration<ProductRootTranslation>
{
    public void Configure(EntityTypeBuilder<ProductRootTranslation> builder)
    {
        builder.ToTable("merchelloProductRootTranslations");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.Culture).IsRequired().HasMaxLength(20);
        builder.Property(x => x.RootName).HasMaxLength(500);
        builder.Property(x => x.RootUrl).HasMaxLength(450);
        builder.Property(x => x.PageTitle).HasMaxLength(200);
        builder.Property(x => x.MetaDescription).HasMaxLength(500);

        builder.Property(x => x.DateUpdatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasIndex(x => new { x.ProductRootId, x.Culture }).IsUnique();
        builder.HasIndex(x => new { x.Culture, x.RootUrl })
            .HasFilter("[RootUrl] IS NOT NULL");

        builder.HasOne(x => x.ProductRoot)
            .WithMany()
            .HasForeignKey(x => x.ProductRootId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
