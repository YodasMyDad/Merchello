using Merchello.Core.Locality.Dtos;

namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Response from checkout initialization containing basket, shipping groups,
/// and auto-selected shipping options.
/// </summary>
public class InitializeCheckoutResponseDto
{
    public bool Success { get; set; }
    public string? Message { get; set; }
    public Dictionary<string, string>? Errors { get; set; }

    /// <summary>
    /// The basket with calculated totals including auto-selected shipping.
    /// </summary>
    public CheckoutBasketDto? Basket { get; set; }

    /// <summary>
    /// Shipping groups with available options and auto-selected option per group.
    /// </summary>
    public List<ShippingGroupDto>? ShippingGroups { get; set; }

    /// <summary>
    /// Combined shipping total for all groups (convenience for express checkout display).
    /// </summary>
    public decimal CombinedShippingTotal { get; set; }

    /// <summary>
    /// Formatted combined shipping total.
    /// </summary>
    public string FormattedCombinedShippingTotal { get; set; } = string.Empty;

    /// <summary>
    /// Whether shipping was auto-selected (true) or needs manual selection (false).
    /// </summary>
    public bool ShippingAutoSelected { get; set; }

    /// <summary>
    /// Number of decimal places for the display currency (e.g., 2 for GBP, 0 for JPY, 3 for BHD).
    /// </summary>
    public int CurrencyDecimalPlaces { get; set; } = 2;

    /// <summary>
    /// User-facing warnings (e.g., discount codes invalidated after destination/shipping update).
    /// </summary>
    public List<string> Warnings { get; set; } = [];

    /// <summary>
    /// Active checkout fulfillment mode ("ship" or "pickup").
    /// </summary>
    public string FulfillmentMode { get; set; } = "ship";

    /// <summary>
    /// True when at least one store-allowed Click &amp; Collect pickup location exists.
    /// </summary>
    public bool HasPickupLocations { get; set; }

    /// <summary>
    /// Selected pickup warehouse ID when in pickup mode.
    /// </summary>
    public Guid? SelectedPickupWarehouseId { get; set; }

    /// <summary>
    /// Store-allowed Click &amp; Collect pickup locations.
    /// </summary>
    public List<CheckoutShippingOptionDto> PickupLocations { get; set; } = [];

    /// <summary>
    /// Restored shopper shipping address when switching from "pickup" back to "ship" mode.
    /// </summary>
    public AddressDto? ShippingAddress { get; set; }

    /// <summary>
    /// Restored <c>ShippingSameAsBilling</c> flag when switching from "pickup" back to "ship" mode.
    /// </summary>
    public bool? ShippingSameAsBilling { get; set; }

    /// <summary>
    /// Optional shareable discount code captured via <c>/discount/{code}</c> or <c>?discount=</c>
    /// that is currently queued waiting for an eligible basket.
    /// </summary>
    public string? PendingDiscountCode { get; set; }
}
