using Merchello.Core.BackInStock.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.BackInStock.Mapping;

public class BackInStockSubscriptionDbMapping : IEntityTypeConfiguration<BackInStockSubscription>
{
    public void Configure(EntityTypeBuilder<BackInStockSubscription> builder)
    {
        builder.ToTable("merchelloBackInStockSubscriptions");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();

        builder.Property(x => x.StoreId).IsRequired(false);
        builder.HasIndex(x => x.StoreId);

        builder.Property(x => x.ProductRootId).IsRequired();
        builder.HasIndex(x => x.ProductRootId);

        builder.Property(x => x.ProductId).IsRequired();
        builder.HasIndex(x => x.ProductId);

        builder.Property(x => x.CustomerId).IsRequired(false);
        builder.HasIndex(x => x.CustomerId);

        builder.Property(x => x.Email)
            .IsRequired()
            .HasMaxLength(254);

        builder.Property(x => x.NormalizedEmail)
            .IsRequired()
            .HasMaxLength(254);

        builder.Property(x => x.Culture)
            .HasMaxLength(20);

        builder.Property(x => x.Status)
            .IsRequired()
            .HasDefaultValue(BackInStockSubscriptionStatus.Active);

        builder.Property(x => x.UnsubscribeNonce)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(x => x.DateCreatedUtc)
            .IsRequired()
            .HasConversion(
                v => NormalizeToUtc(v),
                v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.Property(x => x.NotifiedAtUtc)
            .IsRequired(false)
            .HasConversion(
                v => v.HasValue ? NormalizeToUtc(v.Value) : (DateTime?)null,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        builder.Property(x => x.UnsubscribedAtUtc)
            .IsRequired(false)
            .HasConversion(
                v => v.HasValue ? NormalizeToUtc(v.Value) : (DateTime?)null,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        builder.Property(x => x.ExpiredAtUtc)
            .IsRequired(false)
            .HasConversion(
                v => v.HasValue ? NormalizeToUtc(v.Value) : (DateTime?)null,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        builder.Property(x => x.NotificationAttempts)
            .IsRequired()
            .HasDefaultValue(0);

        builder.Property(x => x.LastError)
            .HasMaxLength(500);

        // Paired filtered unique indexes for nullable StoreId on active subscriptions (Status = 0)
        builder.HasIndex(x => new { x.ProductId, x.NormalizedEmail })
            .IsUnique()
            .HasFilter("[StoreId] IS NULL AND [Status] = 0")
            .HasDatabaseName("IX_merchelloBackInStockSubscriptions_Product_Email_Global");

        builder.HasIndex(x => new { x.StoreId, x.ProductId, x.NormalizedEmail })
            .IsUnique()
            .HasFilter("[StoreId] IS NOT NULL AND [Status] = 0")
            .HasDatabaseName("IX_merchelloBackInStockSubscriptions_Store_Product_Email");

        builder.HasIndex(x => new { x.Status, x.ProductId, x.DateCreatedUtc })
            .HasDatabaseName("IX_merchelloBackInStockSubscriptions_Status_Product_Date");

        // Cascade when Product is deleted; NoAction on ProductRoot to avoid SQL Server multiple cascade paths
        builder.HasOne(x => x.Product)
            .WithMany()
            .HasForeignKey(x => x.ProductId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(x => x.ProductRoot)
            .WithMany()
            .HasForeignKey(x => x.ProductRootId)
            .OnDelete(DeleteBehavior.NoAction);
    }

    private static DateTime NormalizeToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}
