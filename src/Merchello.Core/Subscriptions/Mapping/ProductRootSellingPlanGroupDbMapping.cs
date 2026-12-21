using Merchello.Core.Subscriptions.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Subscriptions.Mapping;

public class ProductRootSellingPlanGroupDbMapping : IEntityTypeConfiguration<ProductRootSellingPlanGroup>
{
    public void Configure(EntityTypeBuilder<ProductRootSellingPlanGroup> builder)
    {
        builder.ToTable("merchelloProductRootSellingPlanGroups");
        builder.HasKey(x => new { x.ProductRootId, x.SellingPlanGroupId });
        builder.Property(x => x.SortOrder).HasDefaultValue(0);

        builder.HasOne(x => x.ProductRoot)
            .WithMany(pr => pr.ProductRootSellingPlanGroups)
            .HasForeignKey(x => x.ProductRootId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(x => x.SellingPlanGroup)
            .WithMany(g => g.ProductRootLinks)
            .HasForeignKey(x => x.SellingPlanGroupId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(x => x.SellingPlanGroupId);
    }
}
