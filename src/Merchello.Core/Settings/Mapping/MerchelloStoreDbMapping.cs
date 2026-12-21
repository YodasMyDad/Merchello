using Merchello.Core.Discounts.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Settings.Mapping;

public class MerchelloStoreDbMapping : IEntityTypeConfiguration<MerchelloStore>
{
    public void Configure(EntityTypeBuilder<MerchelloStore> builder)
    {
        builder.ToTable("merchelloStores");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.StoreKey)
            .IsRequired()
            .HasMaxLength(64)
            .HasDefaultValue("default");

        builder.HasIndex(x => x.StoreKey).IsUnique();

        builder.Property(x => x.DisplayName)
            .IsRequired()
            .HasMaxLength(200)
            .HasDefaultValue("");

        builder.Property(x => x.IsDefault)
            .HasDefaultValue(false);

        builder.Property(x => x.IsActive)
            .HasDefaultValue(true)
            .ValueGeneratedNever();

        builder.Property(x => x.SortOrder)
            .HasDefaultValue(0);

        builder.Property(x => x.RestrictCatalogToAssignedProducts)
            .HasDefaultValue(false);

        builder.Property(x => x.RestrictWarehousesToAssigned)
            .HasDefaultValue(false);

        builder.Property(x => x.AllowedUserGroupKeys)
            .HasColumnName("AllowedUserGroupKeysJson")
            .ToJsonConversion(null);

        builder.HasIndex(x => x.IsDefault);
        builder.HasIndex(x => new { x.IsActive, x.SortOrder });

        builder.Property(x => x.StoreMode)
            .HasDefaultValue(StoreMode.Simple);

        builder.Property(x => x.DefaultWarehouseId);

        builder.Property(x => x.SetupCompleted)
            .HasDefaultValue(false);

        builder.Property(x => x.SetupCompletedUtc)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        builder.Property(x => x.GettingStartedDismissed)
            .HasDefaultValue(false);

        builder.Property(x => x.StoreCurrencyCode)
            .HasMaxLength(3);

        builder.Property(x => x.DefaultShippingCountry)
            .HasMaxLength(2);

        builder.Property(x => x.InvoiceNumberPrefix)
            .IsRequired()
            .HasMaxLength(20)
            .HasDefaultValue("INV-");

        builder.Property(x => x.InvoiceNumberTemplate)
            .HasMaxLength(100);

        builder.Property(x => x.OrderRoundingMode)
            .HasDefaultValue(OrderRoundingMode.Default);

        builder.Property(x => x.DiscountSelectionMode)
            .HasDefaultValue(DiscountSelectionMode.Priority);

        builder.Property(x => x.TaxCalculationSource)
            .HasDefaultValue(TaxCalculationSource.Destination);

        builder.Property(x => x.MeasurementSystem)
            .HasDefaultValue(MeasurementSystem.Metric);

        builder.Property(x => x.FreezeBasketPrices)
            .HasDefaultValue(false);

        builder.Property(x => x.PriceFreezeDurationMinutes)
            .HasDefaultValue(1440)
            .ValueGeneratedNever();

        builder.Property(x => x.DisplayPricesIncTax).HasDefaultValue(false);
        builder.Property(x => x.PricesIncludeTax).HasDefaultValue(false);
        builder.Property(x => x.ShippingPricesIncludeTax).HasDefaultValue(false);
        builder.Property(x => x.EnableCrossBorderDynamicVat).HasDefaultValue(false);
        builder.Property(x => x.HomeTaxCountryCode).HasMaxLength(2);
        builder.Property(x => x.ShowStockLevels).HasDefaultValue(false);
        builder.Property(x => x.LowStockThreshold)
            .HasDefaultValue(5)
            .ValueGeneratedNever();
        builder.Property(x => x.HeadlessCatalogRequireApiKey).HasDefaultValue(false);
        builder.Property(x => x.OrderStatusSigningSecret).HasMaxLength(200);

        builder.Property(x => x.StoreName)
            .IsRequired()
            .HasMaxLength(200)
            .HasDefaultValue("");

        builder.Property(x => x.StoreEmail).HasMaxLength(254);
        builder.Property(x => x.StorePhone).HasMaxLength(50);
        builder.Property(x => x.StoreWebsiteUrl).HasMaxLength(500);
        builder.Property(x => x.StoreAddress)
            .IsRequired()
            .HasMaxLength(2000)
            .HasDefaultValue("");
        builder.Property(x => x.Ucp)
            .HasColumnName("UcpJson")
            .ToJsonConversion(null);

        builder.Property(x => x.InvoiceReminders)
            .HasColumnName("InvoiceRemindersJson")
            .ToJsonConversion(null);

        builder.Property(x => x.Policies)
            .HasColumnName("PoliciesJson")
            .ToJsonConversion(null);

        builder.Property(x => x.Checkout)
            .HasColumnName("CheckoutJson")
            .ToJsonConversion(null);

        builder.Property(x => x.AbandonedCheckout)
            .HasColumnName("AbandonedCheckoutJson")
            .ToJsonConversion(null);

        builder.Property(x => x.Email)
            .HasColumnName("EmailJson")
            .ToJsonConversion(null);

        builder.Property(x => x.Mcp)
            .HasColumnName("McpJson")
            .ToJsonConversion(null);

        builder.Property(x => x.Reviews)
            .HasColumnName("ReviewsJson")
            .ToJsonConversion(null);

        builder.Property(x => x.Returns)
            .HasColumnName("ReturnsJson")
            .ToJsonConversion(null);

        builder.Property(x => x.BackInStock)
            .HasColumnName("BackInStockJson")
            .ToJsonConversion(null);

        builder.Property(x => x.DateCreatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.Property(x => x.DateUpdatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
    }
}
