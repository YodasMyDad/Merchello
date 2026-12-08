using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Products.Mapping;

public class ProductRootDbMapping : IEntityTypeConfiguration<ProductRoot>
{
    public void Configure(EntityTypeBuilder<ProductRoot> builder)
    {
        builder.ToTable("merchelloProductRoots");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();

        builder.HasOne(d => d.ProductType)
            .WithMany(p => p.Products)
            .HasForeignKey(d => d.ProductTypeId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(x => x.TaxGroup)
            .WithMany(x => x.Products)
            .HasForeignKey(x => x.TaxGroupId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Property(x => x.ProductOptions).ToJsonConversion(null);
        builder.Property(x => x.RootImages).ToJsonConversion(null);
        builder.Property(x => x.GoogleShoppingFeedCategory).HasMaxLength(1000);
        builder.Property(x => x.ShoppingFeedBrand).HasMaxLength(150);
        builder.Property(x => x.ShoppingFeedCondition).HasMaxLength(20).HasDefaultValue("new");
        // Max 850 nvarchar chars (1,700 bytes) to stay within SQL Server's nonclustered index key limit
        builder.Property(x => x.RootUrl).HasMaxLength(850);
        builder.Property(x => x.DefaultPackageConfigurations).ToJsonConversion(4000);

        // SEO fields
        builder.Property(x => x.MetaDescription).HasMaxLength(200);
        builder.Property(x => x.PageTitle).HasMaxLength(100);
        builder.Property(x => x.OpenGraphImage).HasMaxLength(50);
        builder.Property(x => x.CanonicalUrl).HasMaxLength(1000);

        // Element Type selection + property data (stores JSON from selected Element Type)
        builder.Property(x => x.ElementTypeAlias).HasMaxLength(200);
        builder.Property(x => x.ElementPropertyData);

        // View selection for front-end rendering
        builder.Property(x => x.ViewAlias).HasMaxLength(200);

        // Extended data for digital products and plugin metadata
        builder.Property(x => x.ExtendedData).ToJsonConversion(null);

        // Shipping restriction
        builder.Property(x => x.AllowExternalCarrierShipping).HasDefaultValue(true);

        // Subscription properties
        builder.Property(x => x.IsSubscriptionProduct).HasDefaultValue(false);

        // Index for front-end URL routing performance
        builder.HasIndex(x => x.RootUrl);
        builder.HasIndex(x => x.ProductTypeId);
    }
}
