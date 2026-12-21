using Merchello.Core.Products.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Products.Mapping;

public class ProductRootTagDbMapping : IEntityTypeConfiguration<ProductRootTag>
{
    public void Configure(EntityTypeBuilder<ProductRootTag> builder)
    {
        builder.ToTable("merchelloProductRootTags");

        builder.HasKey(x => new { x.ProductRootId, x.ProductTagId });

        builder.HasOne(x => x.ProductRoot)
            .WithMany(pr => pr.ProductRootTags)
            .HasForeignKey(x => x.ProductRootId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(x => x.ProductTag)
            .WithMany(t => t.ProductRootTags)
            .HasForeignKey(x => x.ProductTagId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(x => x.ProductTagId);
    }
}
