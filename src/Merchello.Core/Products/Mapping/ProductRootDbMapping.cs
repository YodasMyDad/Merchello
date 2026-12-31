using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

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
        builder.Property(x => x.Vendor).HasMaxLength(200);
        builder.Property(x => x.ShoppingFeedBrand).HasMaxLength(150);
        builder.Property(x => x.ShoppingFeedCondition).HasMaxLength(20).HasDefaultValue("new");
        // Max 850 nvarchar chars (1,700 bytes) to stay within SQL Server's nonclustered index key limit
        builder.Property(x => x.RootUrl).HasMaxLength(850);
        builder.Property(x => x.DefaultPackageConfigurations).ToJsonConversion(4000);

        // SEO fields
        builder.Property(x => x.MetaDescription).HasMaxLength(200);
        builder.Property(x => x.PageTitle).HasMaxLength(100);
        builder.Property(x => x.OpenGraphImage).HasMaxLength(255);
        builder.Property(x => x.CanonicalUrl).HasMaxLength(1000);

        // Element Type selection + property data (stores JSON from selected Element Type)
        builder.Property(x => x.ElementTypeAlias).HasMaxLength(200);
        builder.Property(x => x.ElementPropertyData);

        // View selection for front-end rendering
        builder.Property(x => x.ViewAlias).HasMaxLength(200);

        // Extended data for digital products and plugin metadata
        builder.Property(x => x.ExtendedData).HasConversion(
            new ValueConverter<Dictionary<string, object>, string>(
                v => ProductRootExtendedData.Serialize(v),
                v => ProductRootExtendedData.Deserialize(v)),
            new ValueComparer<Dictionary<string, object>>(
                (l, r) => ProductRootExtendedData.Serialize(l) == ProductRootExtendedData.Serialize(r),
                v => ProductRootExtendedData.Serialize(v).GetHashCode(),
                v => ProductRootExtendedData.Deserialize(ProductRootExtendedData.Serialize(v))));

        // Shipping restriction
        builder.Property(x => x.AllowExternalCarrierShipping).HasDefaultValue(true);

        // Subscription properties
        builder.Property(x => x.IsSubscriptionProduct).HasDefaultValue(false);

        // Publishing lifecycle & scheduling (P5.3 — DEFAULT 10 = Active so upgraded catalogs stay live;
        // explicit sentinel -1 ensures EF Core ALWAYS persists ProductStatus.Draft = 0 on INSERT!)
        builder.Property(x => x.Status)
            .IsRequired()
            .HasDefaultValue(ProductStatus.Active)
            .HasSentinel((ProductStatus)(-1));
        builder.Property(x => x.PublishAtUtc)
            .IsRequired(false)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);
        builder.Property(x => x.UnpublishAtUtc)
            .IsRequired(false)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        // Index for front-end URL routing performance
        builder.HasIndex(x => x.RootUrl);
        builder.HasIndex(x => x.ProductTypeId);
        builder.HasIndex(x => x.Status);
        builder.HasIndex(x => x.Vendor);
    }
}
