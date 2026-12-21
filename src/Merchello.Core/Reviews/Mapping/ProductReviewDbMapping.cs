using Merchello.Core.Reviews.Models;
using Merchello.Core.Shared.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Reviews.Mapping;

public class ProductReviewDbMapping : IEntityTypeConfiguration<ProductReview>
{
    public void Configure(EntityTypeBuilder<ProductReview> builder)
    {
        builder.ToTable("merchelloProductReviews");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.StoreId).IsRequired(false);
        builder.Property(x => x.ProductRootId).IsRequired();
        builder.Property(x => x.ProductId).IsRequired(false);
        builder.Property(x => x.CustomerId).IsRequired(false);
        builder.Property(x => x.InvoiceId).IsRequired(false);
        builder.Property(x => x.OrderId).IsRequired(false);

        builder.Property(x => x.AuthorName).IsRequired().HasMaxLength(200);
        builder.Property(x => x.AuthorEmail).HasMaxLength(320);
        builder.Property(x => x.ReviewerLocation).HasMaxLength(150);
        builder.Property(x => x.VariantSummary).HasMaxLength(300);
        builder.Property(x => x.Rating).IsRequired();
        builder.Property(x => x.Title).HasMaxLength(200);
        builder.Property(x => x.Body).IsRequired().HasMaxLength(5000);
        builder.Property(x => x.Status).HasDefaultValue(ReviewStatus.Pending);
        builder.Property(x => x.IsVerifiedBuyer).HasDefaultValue(false);
        builder.Property(x => x.HelpfulYesCount).HasDefaultValue(0);
        builder.Property(x => x.HelpfulNoCount).HasDefaultValue(0);
        builder.Property(x => x.MerchantReply).HasMaxLength(4000);
        builder.Property(x => x.MerchantReplyDateUtc)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);
        builder.Property(x => x.MerchantReplyAuthorName).HasMaxLength(200);
        builder.Property(x => x.PhotosJson);
        builder.Property(x => x.SourceProvider)
            .IsRequired()
            .HasMaxLength(100)
            .HasDefaultValue(Constants.ReviewProviders.Aliases.Merchello);
        builder.Property(x => x.ExternalReviewId).HasMaxLength(200);
        builder.Property(x => x.DateReviewedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
        builder.Property(x => x.DateCreatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
        builder.Property(x => x.DateUpdatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
        builder.Property(x => x.IsAnonymized).HasDefaultValue(false);
        builder.Property(x => x.ExtendedData).ToJsonConversion(null);

        // Relationships
        builder.HasOne(x => x.ProductRoot)
            .WithMany()
            .HasForeignKey(x => x.ProductRootId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(x => x.Customer)
            .WithMany()
            .HasForeignKey(x => x.CustomerId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne(x => x.Invoice)
            .WithMany()
            .HasForeignKey(x => x.InvoiceId)
            .OnDelete(DeleteBehavior.SetNull);

        // Paired filtered unique indexes for external review deduplication (SQLite + SQL Server parity)
        builder.HasIndex(x => new { x.SourceProvider, x.ExternalReviewId })
            .IsUnique()
            .HasFilter("[StoreId] IS NULL AND [ExternalReviewId] IS NOT NULL")
            .HasDatabaseName("IX_merchelloProductReviews_SourceProvider_ExternalReviewId_Global");

        builder.HasIndex(x => new { x.StoreId, x.SourceProvider, x.ExternalReviewId })
            .IsUnique()
            .HasFilter("[StoreId] IS NOT NULL AND [ExternalReviewId] IS NOT NULL")
            .HasDatabaseName("IX_merchelloProductReviews_StoreId_SourceProvider_ExternalReviewId");

        // Paired filtered unique indexes preventing duplicate reviews per authenticated customer per product per store (SQLite + SQL Server parity)
        builder.HasIndex(x => new { x.ProductRootId, x.CustomerId })
            .IsUnique()
            .HasFilter("[StoreId] IS NULL AND [CustomerId] IS NOT NULL")
            .HasDatabaseName("IX_merchelloProductReviews_ProductRootId_CustomerId_Global");

        builder.HasIndex(x => new { x.StoreId, x.ProductRootId, x.CustomerId })
            .IsUnique()
            .HasFilter("[StoreId] IS NOT NULL AND [CustomerId] IS NOT NULL")
            .HasDatabaseName("IX_merchelloProductReviews_StoreId_ProductRootId_CustomerId");

        // Operational indexes
        builder.HasIndex(x => x.StoreId);
        builder.HasIndex(x => new { x.ProductRootId, x.Status, x.DateReviewedUtc });
        builder.HasIndex(x => x.CustomerId);
        builder.HasIndex(x => x.InvoiceId);
        builder.HasIndex(x => x.Status);
        builder.HasIndex(x => x.DateReviewedUtc);
    }
}
