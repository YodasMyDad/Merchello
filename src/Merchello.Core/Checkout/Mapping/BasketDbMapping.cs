using Merchello.Core.Checkout.Models;
using Merchello.Core.Shared.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Checkout.Mapping;

public class BasketDbMapping : IEntityTypeConfiguration<Basket>
{
    public void Configure(EntityTypeBuilder<Basket> builder)
    {
        builder.ToTable("merchelloBaskets");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();
        builder.Property(x => x.StoreId).IsRequired(false);
        builder.HasIndex(x => x.StoreId);
        builder.Property(x => x.LineItems).ToJsonConversion(null);
        builder.Property(x => x.BillingAddress).ToJsonConversion(null);
        builder.Property(x => x.ShippingAddress).ToJsonConversion(null);
        builder.Property(x => x.Currency).HasMaxLength(10);
        builder.Property(x => x.CurrencySymbol).HasMaxLength(10);
        builder.Property(x => x.PricesIncludeTax).HasDefaultValue(false);
        builder.Property(x => x.MarketId).IsRequired(false);
        builder.Property(x => x.Culture).HasMaxLength(20);
        builder.Property(x => x.CustomPropertiesJson);
        builder.Property(x => x.ProtectedExtendedDataJson);
        builder.Property(x => x.CustomerNote).HasMaxLength(2000);
        builder.Property(x => x.DeliveryInstructions).HasMaxLength(1000);
        builder.Property(x => x.IsGift).HasDefaultValue(false);
        builder.Property(x => x.GiftMessage).HasMaxLength(1000);
        builder.Property(x => x.UtmSource).HasMaxLength(200);
        builder.Property(x => x.UtmMedium).HasMaxLength(200);
        builder.Property(x => x.UtmCampaign).HasMaxLength(200);
        builder.Property(x => x.UtmTerm).HasMaxLength(200);
        builder.Property(x => x.UtmContent).HasMaxLength(200);
        builder.Property(x => x.ClickId).HasMaxLength(300);
        builder.Property(x => x.ReferringSite).HasMaxLength(1000);
        builder.Property(x => x.LandingPage).HasMaxLength(1000);
        builder.Property(x => x.AdjustedSubTotal).HasPrecision(18, 4);
        builder.Property(x => x.Discount).HasPrecision(18, 4);
        builder.Property(x => x.SubTotal).HasPrecision(18, 4);
        builder.Property(x => x.Tax).HasPrecision(18, 4);
        builder.Property(x => x.Total).HasPrecision(18, 4);
        builder.Property(x => x.Shipping).HasPrecision(18, 4);
        builder.Property(x => x.PaymentFee).HasPrecision(18, 4);
        builder.Property(x => x.DateCreated).IsRequired();
        builder.Property(x => x.DateUpdated).IsRequired();
        builder.Property(x => x.ConcurrencyStamp).HasMaxLength(36).IsConcurrencyToken();
        builder.HasIndex(x => x.CustomerId)
            .HasFilter("[CustomerId] IS NOT NULL");
        builder.HasIndex(x => x.DateUpdated);

        builder.Ignore(x => x.Errors);
        builder.Ignore(x => x.AvailableShippingQuotes);
        builder.Ignore(x => x.EffectiveShippingTaxRate);
        builder.Ignore(x => x.TaxableShipping);
        builder.Ignore(x => x.AppliedPriceAdjustments);
    }
}
