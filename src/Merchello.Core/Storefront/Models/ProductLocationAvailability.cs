namespace Merchello.Core.Storefront.Models;

/// <summary>
/// Product availability information for a specific shipping location.
/// </summary>
public record ProductLocationAvailability(
    /// <summary>True if any warehouse can ship to this country/region</summary>
    bool CanShipToLocation,

    /// <summary>True if there's stock in warehouses that can ship to this location</summary>
    bool HasStock,

    /// <summary>Total stock available from warehouses that can ship to this location</summary>
    int AvailableStock,

    /// <summary>User-friendly status message (e.g., "In Stock", "Out of Stock", "Not available in United Kingdom")</summary>
    string StatusMessage,

    /// <summary>Whether to show stock counts (from MerchelloSettings.ShowStockLevels)</summary>
    bool ShowStockLevels,

    /// <summary>True when purchasable via backorder capacity rather than immediate on-hand stock</summary>
    bool IsBackorder = false,

    /// <summary>True when the variant is flagged as a pre-order item</summary>
    bool IsPreOrder = false,

    /// <summary>Optional expected release / ship date (UTC) for pre-order or backordered variants</summary>
    DateTime? ExpectedReleaseDateUtc = null,

    /// <summary>True when at least one eligible warehouse permits backordering for this variant</summary>
    bool AllowBackorder = false,

    /// <summary>Maximum quantity orderable (combining on-hand stock and backorder capacity); null indicates unlimited</summary>
    int? MaxOrderableQuantity = null)
{
    /// <summary>Stock up to this number counts as low (from the store settings); null when it is not known</summary>
    public int? LowStockThreshold { get; init; }
}
