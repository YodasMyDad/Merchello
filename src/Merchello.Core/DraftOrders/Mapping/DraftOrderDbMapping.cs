using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Shared.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.DraftOrders.Mapping;

public class DraftOrderDbMapping : IEntityTypeConfiguration<DraftOrder>
{
    public void Configure(EntityTypeBuilder<DraftOrder> builder)
    {
        builder.ToTable("merchelloDraftOrders");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();

        builder.Property(x => x.StoreId).IsRequired(false);
        builder.HasIndex(x => x.StoreId);

        builder.Property(x => x.DraftNumber).IsRequired().HasMaxLength(50);
        builder.HasIndex(x => x.DraftNumber)
            .IsUnique()
            .HasFilter("[StoreId] IS NULL")
            .HasDatabaseName("IX_merchelloDraftOrders_DraftNumber_Global");
        builder.HasIndex(x => new { x.StoreId, x.DraftNumber })
            .IsUnique()
            .HasFilter("[StoreId] IS NOT NULL")
            .HasDatabaseName("IX_merchelloDraftOrders_StoreId_DraftNumber");

        builder.Property(x => x.Status).IsRequired();
        builder.HasIndex(x => x.Status);

        builder.Property(x => x.CustomerEmail).HasMaxLength(254);
        builder.HasIndex(x => x.CustomerId);
        builder.HasOne(x => x.Customer)
            .WithMany()
            .HasForeignKey(x => x.CustomerId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.OwnsOne(x => x.BillingAddress, addr =>
        {
            addr.Property(a => a.Name).HasColumnName("BillingName").HasMaxLength(200);
            addr.Property(a => a.Company).HasColumnName("BillingCompany").HasMaxLength(200);
            addr.Property(a => a.AddressOne).HasColumnName("BillingAddressOne").HasMaxLength(500);
            addr.Property(a => a.AddressTwo).HasColumnName("BillingAddressTwo").HasMaxLength(500);
            addr.Property(a => a.TownCity).HasColumnName("BillingTownCity").HasMaxLength(200);
            addr.Property(a => a.PostalCode).HasColumnName("BillingPostalCode").HasMaxLength(20);
            addr.Property(a => a.Country).HasColumnName("BillingCountry").HasMaxLength(100);
            addr.Property(a => a.CountryCode).HasColumnName("BillingCountryCode").HasMaxLength(10);
            addr.Property(a => a.Email).HasColumnName("BillingEmail").HasMaxLength(254);
            addr.Property(a => a.Phone).HasColumnName("BillingPhone").HasMaxLength(50);
            addr.OwnsOne(a => a.CountyState, cs =>
            {
                cs.Property(c => c.Name).HasColumnName("BillingCountyStateName").HasMaxLength(200);
                cs.Property(c => c.RegionCode).HasColumnName("BillingCountyStateCode").HasMaxLength(10);
            });
        });

        builder.OwnsOne(x => x.ShippingAddress, addr =>
        {
            addr.Property(a => a.Name).HasColumnName("ShippingName").HasMaxLength(200);
            addr.Property(a => a.Company).HasColumnName("ShippingCompany").HasMaxLength(200);
            addr.Property(a => a.AddressOne).HasColumnName("ShippingAddressOne").HasMaxLength(500);
            addr.Property(a => a.AddressTwo).HasColumnName("ShippingAddressTwo").HasMaxLength(500);
            addr.Property(a => a.TownCity).HasColumnName("ShippingTownCity").HasMaxLength(200);
            addr.Property(a => a.PostalCode).HasColumnName("ShippingPostalCode").HasMaxLength(20);
            addr.Property(a => a.Country).HasColumnName("ShippingCountry").HasMaxLength(100);
            addr.Property(a => a.CountryCode).HasColumnName("ShippingCountryCode").HasMaxLength(10);
            addr.Property(a => a.Email).HasColumnName("ShippingEmail").HasMaxLength(254);
            addr.Property(a => a.Phone).HasColumnName("ShippingPhone").HasMaxLength(50);
            addr.OwnsOne(a => a.CountyState, cs =>
            {
                cs.Property(c => c.Name).HasColumnName("ShippingCountyStateName").HasMaxLength(200);
                cs.Property(c => c.RegionCode).HasColumnName("ShippingCountyStateCode").HasMaxLength(10);
            });
        });

        builder.Property(x => x.CurrencyCode).IsRequired().HasMaxLength(3);
        builder.Property(x => x.CurrencySymbol).IsRequired().HasMaxLength(10);
        builder.Property(x => x.StoreCurrencyCode).IsRequired().HasMaxLength(3);

        builder.Property(x => x.ShippingName).HasMaxLength(200);
        builder.Property(x => x.ShippingAmount).HasPrecision(18, 4);
        builder.Property(x => x.DiscountAmount).HasPrecision(18, 4);
        builder.Property(x => x.DiscountDescription).HasMaxLength(300);
        builder.Property(x => x.SubTotal).HasPrecision(18, 4);
        builder.Property(x => x.Tax).HasPrecision(18, 4);
        builder.Property(x => x.Total).HasPrecision(18, 4);

        builder.Property(x => x.PaymentLinkToken).HasMaxLength(128);
        builder.HasIndex(x => x.PaymentLinkToken)
            .IsUnique()
            .HasFilter("[PaymentLinkToken] IS NOT NULL");

        builder.Property(x => x.PaymentLinkUrl).HasMaxLength(1000);
        builder.Property(x => x.PaymentLinkLandingUrl).HasMaxLength(1000);
        builder.Property(x => x.PurchaseOrder).HasMaxLength(100);
        builder.Property(x => x.Notes).HasMaxLength(2000);
        builder.Property(x => x.CreatedBy).HasMaxLength(255);
        builder.Property(x => x.ExtendedData).ToJsonConversion(null);

        builder.HasIndex(x => x.PaymentLinkExpiresAtUtc);
        builder.HasIndex(x => x.ReserveInventoryUntilUtc);
        builder.HasIndex(x => x.DateCreated);
    }
}
