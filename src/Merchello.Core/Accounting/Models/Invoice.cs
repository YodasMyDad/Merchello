using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Accounting.Models;

public class Invoice
{
    /// <summary>
    /// Basket Id
    /// </summary>
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    /// <summary>
    /// Optional store identifier this invoice belongs to (null for legacy/default store rows).
    /// </summary>
    public Guid? StoreId { get; set; }

    /// <summary>
    /// The customer who placed this order (required).
    /// Customers are auto-created during checkout based on billing email.
    /// </summary>
    public Guid CustomerId { get; set; }

    /// <summary>
    /// The basket this invoice was created from (null for manual orders).
    /// Used to find existing unpaid invoices when a customer returns to checkout,
    /// preventing duplicate "ghost" invoices.
    /// </summary>
    public Guid? BasketId { get; set; }

    /// <summary>
    /// Human-readable invoice number (e.g., "INV-0001")
    /// </summary>
    public string InvoiceNumber { get; set; } = string.Empty;

    /// <summary>
    /// Billing address for this invoice
    /// </summary>
    public Address BillingAddress { get; set; } = new();

    /// <summary>
    /// Shipping address for this invoice (may differ from billing)
    /// </summary>
    public Address ShippingAddress { get; set; } = new();

    /// <summary>
    /// Sales channel (e.g., "Online Store", "Shop", "POS")
    /// </summary>
    public string Channel { get; set; } = "Online Store";

    /// <summary>
    /// Customer's purchase order number/reference
    /// </summary>
    public string? PurchaseOrder { get; set; }

    /// <summary>
    /// Whether catalog prices on this invoice were tax-inclusive (gross base pricing snapshot, P4.1).
    /// </summary>
    public bool PricesIncludeTax { get; set; }

    /// <summary>
    /// Optional Market identifier active when this invoice was created (P4.2).
    /// </summary>
    public Guid? MarketId { get; set; }

    /// <summary>
    /// Optional culture code (e.g., "en-GB", "de-DE") used for emails, PDFs, and localized documents (P4.3).
    /// </summary>
    public string? Culture { get; set; }

    /// <summary>
    /// Line items on this invoice
    /// </summary>
    public virtual ICollection<Order>? Orders { get; set; }

    /// <summary>
    /// Payments on this invoice
    /// </summary>
    public virtual ICollection<Payment>? Payments { get; set; }

    /// <summary>
    /// Notes about the invoice including any actions/changes on it
    /// </summary>
    public List<InvoiceNote> Notes { get; set; } = [];

    /// <summary>
    /// Holds the sub total of the basket
    /// </summary>
    public decimal SubTotal { get; set; }

    /// <summary>
    /// Customer's currency (what they see/pay) - ISO 4217.
    /// </summary>
    public string CurrencyCode { get; set; } = "USD";

    /// <summary>
    /// Snapshot currency symbol for display convenience.
    /// </summary>
    public string CurrencySymbol { get; set; } = "$";

    /// <summary>
    /// Store currency snapshot (protects reporting if store settings ever change) - ISO 4217.
    /// </summary>
    public string StoreCurrencyCode { get; set; } = "USD";

    /// <summary>
    /// Pricing FX rate locked for the order (presentment -> store).
    /// </summary>
    public decimal? PricingExchangeRate { get; set; }

    /// <summary>
    /// Pricing FX rate source identifier (e.g. "frankfurter", "manual").
    /// </summary>
    public string? PricingExchangeRateSource { get; set; }

    /// <summary>
    /// UTC timestamp when PricingExchangeRate was locked.
    /// </summary>
    public DateTime? PricingExchangeRateTimestampUtc { get; set; }

    /// <summary>
    /// Holds any discount amount one the invoice as a whole
    /// </summary>
    public decimal Discount { get; set; }

    /// <summary>
    /// Store currency equivalent of SubTotal (for reporting).
    /// </summary>
    public decimal? SubTotalInStoreCurrency { get; set; }

    /// <summary>
    /// Store currency equivalent of Discount (for reporting).
    /// </summary>
    public decimal? DiscountInStoreCurrency { get; set; }

    /// <summary>
    /// Subtotal after discounts are applied
    /// </summary>
    public decimal AdjustedSubTotal { get; set; }

    /// <summary>
    /// Holds any tax amount on the invoice as a whole
    /// </summary>
    public decimal Tax { get; set; }

    /// <summary>
    /// Store currency equivalent of Tax (for reporting).
    /// </summary>
    public decimal? TaxInStoreCurrency { get; set; }

    /// <summary>
    /// Holds the Total of the invoice
    /// </summary>
    public decimal Total { get; set; }

    /// <summary>
    /// Store currency equivalent of Total (for reporting).
    /// </summary>
    public decimal? TotalInStoreCurrency { get; set; }

    /// <summary>
    /// Payment method fee / surcharge in invoice currency (null when no payment fee applies).
    /// </summary>
    public decimal? PaymentFee { get; set; }

    /// <summary>
    /// Store currency equivalent of PaymentFee (for reporting).
    /// </summary>
    public decimal? PaymentFeeInStoreCurrency { get; set; }

    /// <summary>
    /// Date invoice was created
    /// </summary>
    public DateTime DateCreated { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Date invoice was last updated
    /// </summary>
    public DateTime DateUpdated { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Payment due date for account customers with payment terms.
    /// Null means payment is due immediately (standard customer).
    /// Set automatically from Customer.PaymentTermsDays when invoice is created.
    /// </summary>
    public DateTime? DueDate { get; set; }

    /// <summary>
    /// Whether the invoice has been soft-deleted
    /// </summary>
    public bool IsDeleted { get; set; }

    /// <summary>
    /// Date the invoice was soft-deleted (null if not deleted)
    /// </summary>
    public DateTime? DateDeleted { get; set; }

    /// <summary>
    /// Whether the invoice has been cancelled
    /// </summary>
    public bool IsCancelled { get; set; }

    /// <summary>
    /// Date the invoice was cancelled (null if not cancelled)
    /// </summary>
    public DateTime? DateCancelled { get; set; }

    /// <summary>
    /// Reason for cancellation
    /// </summary>
    public string? CancellationReason { get; set; }

    /// <summary>
    /// Name of the user who cancelled the invoice
    /// </summary>
    public string? CancelledBy { get; set; }

    /// <summary>
    /// General-purpose extended data for storing additional invoice data.
    /// Used for payment links, custom metadata, and integration data.
    /// </summary>
    public Dictionary<string, object> ExtendedData { get; set; } = [];

    /// <summary>
    /// Source tracking information for analytics and auditing.
    /// Captures where and how the invoice was created (web checkout, UCP agent, API, POS, etc.).
    /// </summary>
    public InvoiceSource? Source { get; set; }

    /// <summary>
    /// JSON-serialized list of merchant tags assigned to this invoice/order.
    /// </summary>
    public string? TagsJson { get; set; }

    /// <summary>
    /// Parsed tags assigned to this invoice/order.
    /// </summary>
    [NotMapped]
    public List<string> Tags => InvoiceTagHelper.ParseTags(TagsJson);

    /// <summary>
    /// Replaces the invoice's tags with a normalized, deduplicated list.
    /// </summary>
    public void SetTags(IEnumerable<string>? tags)
    {
        var normalized = InvoiceTagHelper.NormalizeTags(tags);
        TagsJson = normalized.Count > 0 ? JsonSerializer.Serialize(normalized) : null;
    }

    /// <summary>
    /// Whether this invoice/order has been archived out of the active fulfillment queue.
    /// </summary>
    public bool IsArchived { get; set; }

    /// <summary>
    /// UTC timestamp when this invoice/order was archived (null if active).
    /// </summary>
    public DateTime? ArchivedAtUtc { get; set; }

    /// <summary>
    /// Optional customer-provided order note captured during checkout.
    /// </summary>
    public string? CustomerNote { get; set; }

    /// <summary>
    /// Optional delivery instructions captured during checkout (e.g., gate code, safe place).
    /// </summary>
    public string? DeliveryInstructions { get; set; }

    /// <summary>
    /// Whether the customer marked this order as a gift (auto-hides prices on packing slips).
    /// </summary>
    public bool IsGift { get; set; }

    /// <summary>
    /// Optional gift message printed on packing slips and forwarded to fulfilment providers.
    /// </summary>
    public string? GiftMessage { get; set; }

    /// <summary>
    /// Marketing attribution UTM source captured on the basket/session (e.g., "google", "meta").
    /// </summary>
    public string? UtmSource { get; set; }

    /// <summary>
    /// Marketing attribution UTM medium captured on the basket/session (e.g., "cpc", "paid_social").
    /// </summary>
    public string? UtmMedium { get; set; }

    /// <summary>
    /// Marketing attribution UTM campaign captured on the basket/session.
    /// </summary>
    public string? UtmCampaign { get; set; }

    /// <summary>
    /// Marketing attribution UTM term captured on the basket/session.
    /// </summary>
    public string? UtmTerm { get; set; }

    /// <summary>
    /// Marketing attribution UTM content captured on the basket/session.
    /// </summary>
    public string? UtmContent { get; set; }

    /// <summary>
    /// Ad-platform click identifier captured on the basket/session (e.g., gclid, fbclid, ttclid, epik).
    /// </summary>
    public string? ClickId { get; set; }

    /// <summary>
    /// External referring site URL captured when the shopper arrived on the storefront.
    /// </summary>
    public string? ReferringSite { get; set; }

    /// <summary>
    /// Storefront landing page path where the shopper first arrived.
    /// </summary>
    public string? LandingPage { get; set; }
}
