namespace Merchello.Core.Storefront.Models;

/// <summary>
/// Availability information for a single basket item at a shipping location.
/// </summary>
public record BasketItemLocationAvailability(
    /// <summary>The basket line item ID</summary>
    Guid LineItemId,

    /// <summary>The product variant ID</summary>
    Guid ProductId,

    /// <summary>True if this item can ship to the location</summary>
    bool CanShipToLocation,

    /// <summary>True if there's sufficient stock for this item</summary>
    bool HasStock,

    /// <summary>User-friendly status message</summary>
    string StatusMessage,

    /// <summary>True when this line item relies on backorder capacity rather than immediate on-hand stock</summary>
    bool IsBackorder = false,

    /// <summary>True when the variant is marked as a pre-order item</summary>
    bool IsPreOrder = false,

    /// <summary>Optional expected release / ship date (UTC) for pre-order or backordered items</summary>
    DateTime? ExpectedReleaseDateUtc = null);
