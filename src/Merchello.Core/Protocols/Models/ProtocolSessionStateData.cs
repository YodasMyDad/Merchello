using Merchello.Core.Checkout.Models;
using Merchello.Core.Locality.Models;

namespace Merchello.Core.Protocols.Models;

/// <summary>
/// Structured JSON payload stored inside <see cref="ProtocolSession.StateJson"/>.
/// </summary>
public class ProtocolSessionStateData
{
    public Address? BillingAddress { get; set; }

    public Address? ShippingAddress { get; set; }

    public Dictionary<Guid, string> SelectedShippingOptions { get; set; } = [];

    public Dictionary<Guid, DateTime> SelectedDeliveryDates { get; set; } = [];

    public Dictionary<Guid, QuotedShippingCost> QuotedShippingCosts { get; set; } = [];

    public bool ShippingSameAsBilling { get; set; } = true;

    public bool AcceptsMarketing { get; set; }

    public bool? HasExplicitMarketingPreference { get; set; }

    public string? CustomerNote { get; set; }

    public string? DeliveryInstructions { get; set; }

    public bool IsGift { get; set; }

    public string? GiftMessage { get; set; }

    public string FulfillmentMode { get; set; } = "ship";

    public Guid? SelectedPickupWarehouseId { get; set; }

    public string? BuyerFirstName { get; set; }

    public string? BuyerLastName { get; set; }

    public string? BuyerEmail { get; set; }

    public string? BuyerPhoneNumber { get; set; }

    public string? SelectedDestinationId { get; set; }

    public List<string> RequestedDiscountCodes { get; set; } = [];

    public Dictionary<string, ProtocolConsentPurposeData>? BuyerConsent { get; set; }

    public string? ContextJson { get; set; }

    public string? SignalsJson { get; set; }

    public string? AttributionJson { get; set; }

    public List<string> NegotiatedCapabilities { get; set; } = [];

    public bool? SupportsMultiGroup { get; set; }

    public bool Ap2Required { get; set; }

    /// <summary>
    /// What the agent's profile says about the agent, such as its webhook URL. Kept for the order of a buyer who pays on
    /// the checkout page.
    /// </summary>
    public Dictionary<string, object>? SourceMetadata { get; set; }

    /// <summary>
    /// Cached canonical response JSON for terminal states (completed/canceled) so subsequent GET requests
    /// return the final checkout representation even after the working basket is deleted.
    /// </summary>
    public string? TerminalSnapshotJson { get; set; }

    /// <summary>
    /// What the agent saw in the last answer. It pays exactly that, or is told what changed.
    /// </summary>
    public ShownCheckout? Shown { get; set; }
}
