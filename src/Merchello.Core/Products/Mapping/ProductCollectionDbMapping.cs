using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Products.Mapping;

public class ProductCollectionDbMapping : IEntityTypeConfiguration<ProductCollection>
{
    public void Configure(EntityTypeBuilder<ProductCollection> builder)
    {
        builder.ToTable("merchelloProductCollections");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();
        builder.Property(x => x.Name).IsRequired().HasMaxLength(500);

        // Rich metadata & SEO fields (additive, nullable or safe SQL defaults)
        builder.Property(x => x.Slug).HasMaxLength(500).IsRequired(false);
        builder.HasIndex(x => x.Slug)
            .IsUnique()
            .HasFilter("[Slug] IS NOT NULL");

        builder.Property(x => x.Description).IsRequired(false);
        builder.Property(x => x.ImageMediaKey).IsRequired(false);
        builder.Property(x => x.PageTitle).HasMaxLength(200).IsRequired(false);
        builder.Property(x => x.MetaDescription).HasMaxLength(500).IsRequired(false);
        builder.Property(x => x.NoIndex)
            .IsRequired()
            .HasDefaultValue(false);

        builder.Property(x => x.DefaultSortOrder)
            .IsRequired()
            .HasDefaultValue(CollectionSortOrder.Featured)
            .HasSentinel((CollectionSortOrder)(-1));

        // Automated / Smart Collection configuration
        builder.Property(x => x.CollectionType)
            .IsRequired()
            .HasDefaultValue(CollectionType.Manual)
            .HasSentinel((CollectionType)(-1));
        builder.HasIndex(x => x.CollectionType);

        builder.Property(x => x.RuleMatchMode)
            .IsRequired()
            .HasDefaultValue(CollectionRuleMatchMode.All)
            .HasSentinel((CollectionRuleMatchMode)(-1));

        builder.Property(x => x.Rules)
            .HasColumnName("RulesJson")
            .IsRequired(false)
            .ToNullableJsonConversion(null);

        builder.Property(x => x.LastEvaluatedAtUtc)
            .IsRequired(false)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        builder.Property(x => x.DateCreatedUtc)
            .IsRequired(false)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        builder.Property(x => x.DateUpdatedUtc)
            .IsRequired(false)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        // Preserve existing merchelloProductRootCollections table, PK (CollectionId, ProductRootId),
        // FKs, and ProductRootId index while upgrading to explicit join entity for SortOrder & IsAutomatic.
        builder
            .HasMany(x => x.Products)
            .WithMany(x => x.Collections)
            .UsingEntity<ProductRootCollection>(
                j => j
                    .HasOne(x => x.ProductRoot)
                    .WithMany(x => x.ProductRootCollections)
                    .HasForeignKey(x => x.ProductRootId)
                    .OnDelete(DeleteBehavior.Cascade),
                j => j
                    .HasOne(x => x.Collection)
                    .WithMany(x => x.ProductRootCollections)
                    .HasForeignKey(x => x.CollectionId)
                    .OnDelete(DeleteBehavior.Cascade),
                j =>
                {
                    j.ToTable("merchelloProductRootCollections");
                    j.HasKey(x => new { x.CollectionId, x.ProductRootId });
                    j.Property(x => x.SortOrder)
                        .IsRequired()
                        .HasDefaultValue(0);
                    j.Property(x => x.IsAutomatic)
                        .IsRequired()
                        .HasDefaultValue(false);
                    j.HasIndex(x => x.ProductRootId);
                    j.HasIndex(x => new { x.CollectionId, x.SortOrder });
                }
            );
    }
}
