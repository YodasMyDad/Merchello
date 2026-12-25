using Merchello.Core.Reviews.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Reviews.Mapping;

public class ReviewInvitationDbMapping : IEntityTypeConfiguration<ReviewInvitation>
{
    public void Configure(EntityTypeBuilder<ReviewInvitation> builder)
    {
        builder.ToTable("merchelloReviewInvitations");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.StoreId).IsRequired(false);
        builder.Property(x => x.InvoiceId).IsRequired();
        builder.Property(x => x.OrderId).IsRequired(false);
        builder.Property(x => x.CustomerId).IsRequired(false);
        builder.Property(x => x.CustomerEmail).IsRequired().HasMaxLength(320);
        builder.Property(x => x.CustomerName).IsRequired().HasMaxLength(200);
        builder.Property(x => x.TokenHash).IsRequired().HasMaxLength(128);
        builder.Property(x => x.ReminderTokenHash).HasMaxLength(128);
        builder.Property(x => x.TokenExpiresUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
        builder.Property(x => x.ProviderAlias)
            .IsRequired()
            .HasMaxLength(100)
            .HasDefaultValue(Constants.ReviewProviders.Aliases.Merchello);
        builder.Property(x => x.Status).HasDefaultValue(ReviewInvitationStatus.Scheduled);
        builder.Property(x => x.ScheduledForUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
        builder.Property(x => x.SentAtUtc)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);
        builder.Property(x => x.CompletedAtUtc)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);
        builder.Property(x => x.ReminderSentAtUtc)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);
        builder.Property(x => x.AttemptCount).HasDefaultValue(0);
        builder.Property(x => x.LastError).HasMaxLength(1000);
        builder.Property(x => x.ProductItemsJson);
        builder.Property(x => x.ExternalReferenceId).HasMaxLength(200);
        builder.Property(x => x.DateCreatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasOne(x => x.Invoice)
            .WithMany()
            .HasForeignKey(x => x.InvoiceId)
            .OnDelete(DeleteBehavior.Cascade);

        // Unique per invoice + provider
        builder.HasIndex(x => new { x.InvoiceId, x.ProviderAlias })
            .IsUnique()
            .HasDatabaseName("IX_merchelloReviewInvitations_InvoiceId_ProviderAlias");

        builder.HasIndex(x => x.TokenHash)
            .IsUnique()
            .HasDatabaseName("IX_merchelloReviewInvitations_TokenHash");

        builder.HasIndex(x => x.ReminderTokenHash)
            .HasDatabaseName("IX_merchelloReviewInvitations_ReminderTokenHash");

        builder.HasIndex(x => x.StoreId);
        builder.HasIndex(x => x.CustomerId);
        builder.HasIndex(x => new { x.Status, x.ScheduledForUtc });
    }
}
