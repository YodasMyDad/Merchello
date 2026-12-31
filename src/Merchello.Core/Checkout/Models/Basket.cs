using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Providers.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Checkout.Models;

public class Basket
{
    /// <summary>
    /// Basket Id
    /// </summary>
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    /// <summary>
    /// Optional store identifier this basket belongs to (null for legacy/default store rows).
    /// </summary>
    public Guid? StoreId { get; set; }

    /// <summary>
    /// If a customer is logged in then this will be the customers id
    /// </summary>
    public Guid? CustomerId { get; set; }

    /// <summary>
    /// Line items in the basket
    /// </summary>
    public List<LineItem> LineItems { get; set; } = [];

    /// <summary>
    /// Date basket was created
    /// </summary>
    public DateTime DateCreated { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Date basket was updated
    /// </summary>
    public DateTime DateUpdated { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Concurrency token to detect conflicting basket modifications (e.g., multiple tabs).
    /// Empty until the basket is stored: a basket with a stamp is only ever updated, never added again.
    /// </summary>
    public string ConcurrencyStamp { get; set; } = string.Empty;

    /// <summary>
    /// Currency of this basket
    /// </summary>
    public string? Currency { get; set; }

    /// <summary>
    /// Currency Symbol for this basket
    /// </summary>
    public string? CurrencySymbol { get; set; }

    /// <summary>
    /// Whether catalog prices in this basket include tax (gross base pricing snapshot, P4.1).
    /// </summary>
    public bool PricesIncludeTax { get; set; }

    /// <summary>
    /// Optional resolved Market identifier for this basket (P4.2).
    /// </summary>
    public Guid? MarketId { get; set; }

    /// <summary>
    /// Optional customer/storefront culture code (e.g., "en-GB", "de-DE") for localization (P4.3).
    /// </summary>
    public string? Culture { get; set; }

    /// <summary>
    /// Holds the sub total of the basket
    /// </summary>
    public decimal SubTotal { get; set; }

    /// <summary>
    /// Holds any discount amount in the basket as a whole
    /// </summary>
    public decimal Discount { get; set; }

    /// <summary>
    /// Subtotal after discounts are applied
    /// </summary>
    public decimal AdjustedSubTotal { get; set; }

    /// <summary>
    /// Holds any tax amount in the basket as a whole
    /// </summary>
    public decimal Tax { get; set; }

    /// <summary>
    /// Effective shipping tax rate percentage (weighted average of line item rates).
    /// Used for tax-inclusive display when shipping uses proportional calculation.
    /// Null when shipping is not taxable or a specific rate was configured.
    /// </summary>
    public decimal? EffectiveShippingTaxRate { get; set; }

    /// <summary>
    /// Whether basket tax is currently estimated.
    /// </summary>
    public bool IsTaxEstimated { get; set; }

    /// <summary>
    /// Reason tax is estimated, when <see cref="IsTaxEstimated"/> is true.
    /// </summary>
    public string? TaxEstimationReason { get; set; }

    /// <summary>
    /// Holds the Total of the basket
    /// </summary>
    public decimal Total { get; set; }

    /// <summary>
    /// Holds the Total of shipping
    /// </summary>
    public decimal Shipping { get; set; }

    /// <summary>
    /// Optional payment method fee / surcharge in store currency when a payment method with a fee is selected.
    /// </summary>
    public decimal? PaymentFee { get; set; }

    /// <summary>
    /// Transient tax amount applied to <see cref="PaymentFee"/> in store currency. Not persisted to DB.
    /// </summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public decimal PaymentFeeTax { get; set; }

    /// <summary>
    /// Transient indicator of whether tax exemption was applied during the most recent calculation. Not persisted to DB.
    /// </summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool IsTaxExempt { get; set; }

    /// <summary>
    /// Portion of <see cref="Shipping"/> that is subject to tax calculation
    /// (excludes shipping providers whose rates already include tax). Not persisted to DB.
    /// </summary>
    public decimal? TaxableShipping { get; set; }

    /// <summary>
    /// Holds a list of errors
    /// </summary>
    public List<BasketError> Errors { get; set; } = [];

    /// <summary>
    /// Billing address used during checkout
    /// </summary>
    public Address BillingAddress { get; set; } = new();

    /// <summary>
    /// Shipping address used during checkout
    /// </summary>
    public Address ShippingAddress { get; set; } = new();

    /// <summary>
    /// Shipping quotes returned by enabled providers during basket calculation.
    /// </summary>
    public List<ShippingRateQuote> AvailableShippingQuotes { get; set; } = [];

    /// <summary>
    /// Audit-tracked price and tender adjustments produced by IPriceAdjuster and IAmountAdjuster implementations.
    /// Not persisted to DB.
    /// </summary>
    public List<PriceAdjustment> AppliedPriceAdjustments { get; set; } = [];

    /// <summary>
    /// Customer-supplied custom checkout/order properties (JSON object, e.g. gift notes, delivery instructions) (P5.3).
    /// </summary>
    public string? CustomPropertiesJson { get; set; }

    /// <summary>
    /// Server-only secure properties (JSON object). NEVER exposed on public storefront or checkout DTOs (P5.3).
    /// </summary>
    public string? ProtectedExtendedDataJson { get; set; }

    /// <summary>
    /// Optional customer-provided order note captured during checkout.
    /// </summary>
    public string? CustomerNote { get; set; }

    /// <summary>
    /// Optional delivery instructions captured during checkout.
    /// </summary>
    public string? DeliveryInstructions { get; set; }

    /// <summary>
    /// Whether the customer marked this order as a gift.
    /// </summary>
    public bool IsGift { get; set; }

    /// <summary>
    /// Optional gift message captured during checkout.
    /// </summary>
    public string? GiftMessage { get; set; }

    /// <summary>
    /// Marketing attribution UTM source (e.g., "google", "meta", "newsletter").
    /// </summary>
    public string? UtmSource { get; set; }

    /// <summary>
    /// Marketing attribution UTM medium (e.g., "cpc", "paid_social", "email").
    /// </summary>
    public string? UtmMedium { get; set; }

    /// <summary>
    /// Marketing attribution UTM campaign name.
    /// </summary>
    public string? UtmCampaign { get; set; }

    /// <summary>
    /// Marketing attribution UTM search term / keyword.
    /// </summary>
    public string? UtmTerm { get; set; }

    /// <summary>
    /// Marketing attribution UTM ad/link content variant.
    /// </summary>
    public string? UtmContent { get; set; }

    /// <summary>
    /// Ad-platform click identifier (e.g., gclid, fbclid, ttclid, epik, msclkid).
    /// </summary>
    public string? ClickId { get; set; }

    /// <summary>
    /// External referring site URL (sanitized, without query string/fragment).
    /// </summary>
    public string? ReferringSite { get; set; }

    /// <summary>
    /// Storefront landing page path where the shopper first arrived.
    /// </summary>
    public string? LandingPage { get; set; }

    /// <summary>
    /// Total quantity of items in the basket (sum of all line item quantities).
    /// </summary>
    public int ItemCount => LineItems.Sum(li => li.Quantity);
}
