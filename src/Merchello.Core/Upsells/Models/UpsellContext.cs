namespace Merchello.Core.Upsells.Models;

using Merchello.Core.Storefront.Models;

/// <summary>
/// The context passed to the upsell engine for evaluation.
/// </summary>
public class UpsellContext
{
    /// <summary>
    /// The authenticated customer ID, if available.
    /// </summary>
    public Guid? CustomerId { get; set; }

    /// <summary>
    /// The customer's basket ID.
    /// </summary>
    public Guid? BasketId { get; set; }

    /// <summary>
    /// Enriched line items from the basket with product metadata for trigger matching.
    /// </summary>
    public List<UpsellContextLineItem> LineItems { get; set; } = [];

    /// <summary>
    /// Customer segment IDs for eligibility checking.
    /// </summary>
    public List<Guid>? CustomerSegmentIds { get; set; }

    /// <summary>
    /// The market of the basket or order, so offers are priced from the same price lists as the charge.
    /// When null, the market follows from the country.
    /// </summary>
    public Guid? MarketId { get; set; }

    /// <summary>
    /// True when the offer belongs to an order that has been placed. Member group prices then follow the member linked
    /// to <see cref="CustomerId"/>, as the charge does, and not the visitor who is signed in.
    /// </summary>
    public bool IsForPlacedOrder { get; set; }

    /// <summary>
    /// The display location being requested.
    /// </summary>
    public UpsellDisplayLocation? Location { get; set; }

    /// <summary>
    /// The customer's shipping country code (e.g., "GB", "US").
    /// Used to filter recommended products to those shippable to the customer's location.
    /// Null when unavailable — region filtering is skipped.
    /// </summary>
    public string? CountryCode { get; set; }

    /// <summary>
    /// Optional state/province code for finer-grained warehouse region filtering.
    /// </summary>
    public string? RegionCode { get; set; }

    /// <summary>
    /// Optional storefront display context for price/tax formatting.
    /// When null, the engine falls back to store currency and default settings.
    /// </summary>
    public StorefrontDisplayContext? DisplayContext { get; set; }

    /// <summary>
    /// Optional checkout mode filter applied before global MaxSuggestionsPerLocation capping
    /// so rules for one mode (e.g., PostPurchase vs Confirmation) never starve another.
    /// </summary>
    public CheckoutUpsellMode? CheckoutModeFilter { get; set; }

    /// <summary>
    /// When true, evaluates only AutoAddToBasket rules regardless of DisplayLocation
    /// and before global MaxSuggestionsPerLocation capping.
    /// </summary>
    public bool AutoAddOnly { get; set; }
}
