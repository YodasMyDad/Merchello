using Merchello.Core.Returns.Models;
using Merchello.Core.Shared.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Returns.Mapping;

public class ReturnDbMapping : IEntityTypeConfiguration<Return>
{
    public void Configure(EntityTypeBuilder<Return> builder)
    {
        builder.ToTable("merchelloReturns");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();

        // Multi-Store scoping
        builder.Property(x => x.StoreId).IsRequired(false);

        // RMA tracking
        builder.Property(x => x.RmaNumber).IsRequired().HasMaxLength(50);

        // Notes
        builder.Property(x => x.CustomerNotes).HasMaxLength(2000);
        builder.Property(x => x.StaffNotes).HasMaxLength(2000);

        // Processing
        builder.Property(x => x.ApprovedBy).HasMaxLength(255);
        builder.Property(x => x.RejectionReason).HasMaxLength(1000);
        builder.Property(x => x.CancellationReason).HasMaxLength(1000);
        builder.Property(x => x.TrackingNumber).HasMaxLength(200);
        builder.Property(x => x.Carrier).HasMaxLength(200);

        // Financial
        builder.Property(x => x.RefundAmount).HasPrecision(18, 4);
        builder.Property(x => x.RestockingFee).HasPrecision(18, 4);
        builder.Property(x => x.CurrencyCode).IsRequired().HasMaxLength(3);
        builder.Property(x => x.RefundAmountInStoreCurrency).HasPrecision(18, 4);

        // Extended data
        builder.Property(x => x.ExtendedData).ToJsonConversion(null);

        // Optimistic concurrency token for multi-node settlement/transition safety
        builder.Property(x => x.ConcurrencyStamp)
            .IsRequired()
            .HasMaxLength(64)
            .HasDefaultValue("")
            .IsConcurrencyToken();

        // Dates
        builder.Property(x => x.DateInTransit)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        // Relationships
        builder.HasOne(x => x.Invoice)
            .WithMany()
            .HasForeignKey(x => x.InvoiceId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(x => x.Order)
            .WithMany()
            .HasForeignKey(x => x.OrderId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(x => x.RefundPayment)
            .WithMany()
            .HasForeignKey(x => x.RefundPaymentId)
            .OnDelete(DeleteBehavior.SetNull);

        // Indexes (paired filtered unique indexes for nullable StoreId)
        builder.HasIndex(x => x.StoreId);
        builder.HasIndex(x => x.RmaNumber)
            .IsUnique()
            .HasFilter("[StoreId] IS NULL")
            .HasDatabaseName("IX_merchelloReturns_RmaNumber_Global");
        builder.HasIndex(x => new { x.StoreId, x.RmaNumber })
            .IsUnique()
            .HasFilter("[StoreId] IS NOT NULL")
            .HasDatabaseName("IX_merchelloReturns_StoreId_RmaNumber");
        builder.HasIndex(x => x.CustomerId);
        builder.HasIndex(x => x.Status);
        builder.HasIndex(x => x.InvoiceId);
        builder.HasIndex(x => x.ExchangeInvoiceId);
    }
}
