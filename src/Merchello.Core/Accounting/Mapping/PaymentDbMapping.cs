using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Accounting.Mapping;

public class PaymentDbMapping : IEntityTypeConfiguration<Payment>
{
    public void Configure(EntityTypeBuilder<Payment> builder)
    {
        builder.ToTable("merchelloPayments");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();
        builder.Property(x => x.PaymentMethod).HasMaxLength(350);
        builder.Property(x => x.TransactionId).HasMaxLength(350);
        builder.Property(x => x.FraudResponse).HasMaxLength(500);
        builder.Property(x => x.RiskScore).HasPrecision(5, 2);
        builder.Property(x => x.RiskScoreSource).HasMaxLength(100);
        builder.Property(x => x.Description).HasMaxLength(1000);
        builder.Property(x => x.Amount).HasPrecision(18, 4);
        builder.Property(x => x.CurrencyCode).IsRequired().HasMaxLength(3);
        builder.Property(x => x.AmountInStoreCurrency).HasPrecision(18, 4);
        builder.Property(x => x.SettlementCurrencyCode).HasMaxLength(3);
        builder.Property(x => x.SettlementExchangeRate).HasPrecision(18, 8);
        builder.Property(x => x.SettlementAmount).HasPrecision(18, 4);
        builder.Property(x => x.SettlementExchangeRateSource).HasMaxLength(100);

        // New fields for payment provider support
        builder.Property(x => x.PaymentProviderAlias).HasMaxLength(100);
        builder.Property(x => x.PaymentType).HasDefaultValue(PaymentType.Payment);
        builder.Property(x => x.RefundReason).HasMaxLength(1000);

        // Invoice relationship
        builder.HasOne(d => d.Invoice)
            .WithMany(p => p.Payments)
            .HasForeignKey(d => d.InvoiceId)
            .OnDelete(DeleteBehavior.Cascade);

        // Self-referential relationship for refunds
        builder.HasOne(x => x.ParentPayment)
            .WithMany(x => x.Refunds)
            .HasForeignKey(x => x.ParentPaymentId)
            .OnDelete(DeleteBehavior.Restrict);

        // Index for efficient payment status calculations in invoice queries
        builder.HasIndex(x => new { x.InvoiceId, x.PaymentSuccess });

        // Unique constraint on TransactionId to prevent duplicate payments from concurrent webhooks
        // Filter allows NULL values (manual payments may not have TransactionId)
        builder.HasIndex(x => x.TransactionId)
            .IsUnique()
            .HasFilter("[TransactionId] IS NOT NULL");

        // Idempotency support columns
        builder.Property(x => x.IdempotencyKey).HasMaxLength(100);
        builder.Property(x => x.WebhookEventId).HasMaxLength(255);

        // Unique index on IdempotencyKey for deduplication (filtered to exclude NULLs)
        builder.HasIndex(x => x.IdempotencyKey)
            .IsUnique()
            .HasFilter("[IdempotencyKey] IS NOT NULL");

        // Unique index on WebhookEventId for webhook deduplication (filtered to exclude NULLs)
        builder.HasIndex(x => x.WebhookEventId)
            .IsUnique()
            .HasFilter("[WebhookEventId] IS NOT NULL");

        // Auth-and-capture and dispute tracking fields
        builder.Property(x => x.CaptureStatus).HasDefaultValue(PaymentCaptureStatus.Captured);
        builder.Property(x => x.AuthorizedAmount).HasPrecision(18, 4);
        builder.Property(x => x.DateCapturedUtc);
        builder.Property(x => x.IsDisputed).HasDefaultValue(false);
        builder.Property(x => x.DisputeStatus).HasMaxLength(100);
        builder.Property(x => x.DisputeReason).HasMaxLength(500);
        builder.Property(x => x.DateDisputedUtc);

        // PaymentResult is a runtime-only property (not persisted)
        builder.Ignore(x => x.PaymentResult);
    }
}
