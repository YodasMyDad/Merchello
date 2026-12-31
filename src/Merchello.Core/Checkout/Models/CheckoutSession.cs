using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Upsells.Models;

namespace Merchello.Core.Checkout.Models;

public class CheckoutSession
{
    /// <summary>
    /// The basket being checked out
    /// </summary>
    public Guid BasketId { get; set; }

    /// <summary>
    /// Billing address
    /// </summary>
    public Address BillingAddress { get; set; } = new();

    /// <summary>
    /// Shipping address
    /// </summary>
    public Address ShippingAddress { get; set; } = new();

    /// <summary>
    /// The email address that the details came with. The addresses can have another one by now, while the rest was left by
    /// somebody else on a shared computer. Without a value the email addresses in the addresses tell.
    /// </summary>
    public string? DetailsEmail { get; set; }

    /// <summary>
    /// Whether shipping address is same as billing
    /// </summary>
    public bool ShippingSameAsBilling { get; set; } = true;

    /// <summary>
    /// Selected shipping option per warehouse shipping group.
    /// Key: GroupId (or WarehouseId for backward compatibility)
    /// Value: SelectionKey ("so:{guid}" for flat-rate, "dyn:{provider}:{serviceCode}" for dynamic)
    /// Note: Multiple groups can exist for the same warehouse when products have different shipping restrictions
    /// </summary>
    public Dictionary<Guid, string> SelectedShippingOptions { get; set; } = [];

    /// <summary>
    /// Quoted shipping costs at the time of selection.
    /// Key: GroupId, Value: QuotedShippingCost record
    /// Used to preserve the rate shown to the customer through checkout completion.
    /// </summary>
    public Dictionary<Guid, QuotedShippingCost> QuotedShippingCosts { get; set; } = [];

    /// <summary>
    /// Selected delivery date per warehouse shipping group (if applicable)
    /// Key: GroupId, Value: Requested delivery date
    /// Only populated for shipping options that allow delivery date selection
    /// </summary>
    public Dictionary<Guid, DateTime> SelectedDeliveryDates { get; set; } = [];

    /// <summary>
    /// Current step in checkout process
    /// </summary>
    public CheckoutStep CurrentStep { get; set; } = CheckoutStep.Information;

    /// <summary>
    /// Whether the customer has opted in to marketing communications.
    /// </summary>
    public bool AcceptsMarketing { get; set; }

    /// <summary>
    /// Whether <see cref="AcceptsMarketing"/> reflects an explicit preference collected in this session
    /// (true after standard checkout address save or explicit express checkout consent, false/null when
    /// express checkout or recovery ran without presenting a marketing checkbox).
    /// </summary>
    public bool? HasExplicitMarketingPreference { get; set; }

    /// <summary>
    /// Optional audit source for marketing consent captured in this session (e.g., "checkout", "express_checkout").
    /// </summary>
    public string? MarketingConsentSource { get; set; }

    /// <summary>
    /// When this checkout session was first created.
    /// Used with AbsoluteTimeoutMinutes to enforce maximum session lifetime.
    /// </summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When this session was last accessed or modified.
    /// Used with SlidingTimeoutMinutes for sliding expiration.
    /// </summary>
    public DateTime LastActivityAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// The invoice ID created from this checkout session.
    /// Used for security validation - ensures the session owns the invoice being paid.
    /// Set when the invoice is created during checkout.
    /// </summary>
    public Guid? InvoiceId { get; set; }

    /// <summary>
    /// Upsell impressions captured during checkout (used for conversion attribution).
    /// Stored in-session to avoid per-impression DB writes.
    /// </summary>
    public List<UpsellImpressionRecord> UpsellImpressions { get; set; } = [];

    /// <summary>
    /// Tracks auto-added upsell products that the customer explicitly removed.
    /// Prevents re-addition during the same checkout session.
    /// </summary>
    public List<RemovedAutoAddRecord> RemovedAutoAddUpsells { get; set; } = [];

    /// <summary>
    /// Selected payment provider alias in checkout (used for payment method fee calculation).
    /// </summary>
    public string? SelectedPaymentProviderAlias { get; set; }

    /// <summary>
    /// Selected payment method alias in checkout (used for payment method fee calculation).
    /// </summary>
    public string? SelectedPaymentMethodAlias { get; set; }

    /// <summary>
    /// Gift cards applied to the active checkout session for full or split-tender payment.
    /// </summary>
    public List<AppliedGiftCardSessionItem> AppliedGiftCards { get; set; } = [];

    /// <summary>
    /// The total of a quote that this browser was shown last, in the currency of the quote. The buyer is never charged
    /// another one without seeing it first. Null for a basket that is not a quote.
    /// </summary>
    public decimal? QuoteTotalShown { get; set; }

    /// <summary>
    /// From when a payment can be of a buyer who read <see cref="QuoteTotalShown"/>, or null when a page showed it first. A
    /// refused payment names the total, and reading takes a moment. A payment that arrives earlier, such as the second
    /// request of a double click, comes from a buyer who had not seen it yet.
    /// </summary>
    public DateTime? QuoteTotalReadFromUtc { get; set; }

    /// <summary>
    /// The total of a quote that this browser's express wallet was given last, for the address in the wallet. The page has
    /// a total of its own, for the address on the page.
    /// </summary>
    public decimal? QuoteTotalInWallet { get; set; }

    /// <summary>
    /// The country and region that <see cref="QuoteTotalInWallet"/> is for.
    /// </summary>
    public string? QuoteWalletDestination { get; set; }

    /// <summary>
    /// As <see cref="QuoteTotalReadFromUtc"/>, for <see cref="QuoteTotalInWallet"/>.
    /// </summary>
    public DateTime? QuoteWalletReadFromUtc { get; set; }

    /// <summary>
    /// Whether this browser loaded a page with the amounts of its quote, and not only sent a step of a page that can still
    /// show amounts from before an upgrade.
    /// </summary>
    public bool IsQuotePageShown { get; set; }

    /// <summary>
    /// Active express checkout provider order ID created for this checkout session (e.g., PayPal Express order ID).
    /// Used to bind server-side order patch mutations to the caller's own session.
    /// </summary>
    public string? ActiveExpressOrderId { get; set; }

    /// <summary>
    /// Payment provider alias associated with <see cref="ActiveExpressOrderId"/> (e.g., "paypal").
    /// </summary>
    public string? ActiveExpressOrderProvider { get; set; }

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
    /// Active fulfillment mode for checkout ("ship" or "pickup"). Defaults to "ship".
    /// </summary>
    public string FulfillmentMode { get; set; } = "ship";

    /// <summary>
    /// Selected pickup warehouse ID when <see cref="FulfillmentMode"/> is "pickup".
    /// </summary>
    public Guid? SelectedPickupWarehouseId { get; set; }

    /// <summary>
    /// Stashed shopper shipping address captured prior to entering "pickup" mode so toggling
    /// Ship -&gt; Pickup -&gt; Ship restores the shopper's entered delivery address cleanly.
    /// </summary>
    public Address? StashedShippingAddress { get; set; }

    /// <summary>
    /// Stashed <see cref="ShippingSameAsBilling"/> flag captured prior to entering "pickup" mode.
    /// </summary>
    public bool? StashedShippingSameAsBilling { get; set; }

    /// <summary>
    /// Sums applied gift card amounts in the session, optionally excluding a specific card ID.
    /// </summary>
    public decimal GetAppliedGiftCardsTotal(Guid? excludeGiftCardId = null) =>
        AppliedGiftCards
            .Where(g => !excludeGiftCardId.HasValue || g.GiftCardId != excludeGiftCardId.Value)
            .Sum(g => g.AppliedAmount);
}

