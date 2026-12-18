using Merchello.Core.Warehouses.Models;

namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// A shipping option available for a shipping group.
/// </summary>
public class CheckoutShippingOptionDto : Merchello.Core.Shipping.Dtos.ShippingOptionBaseDto
{
    /// <summary>
    /// Shipping cost in basket currency.
    /// </summary>
    public decimal Cost { get; set; }

    /// <summary>
    /// Formatted shipping cost (e.g., "£5.99").
    /// </summary>
    public string FormattedCost { get; set; } = string.Empty;

    /// <summary>
    /// Delivery time description (e.g., "Next Day Delivery" or "5-7 days").
    /// </summary>
    public string DeliveryDescription { get; set; } = string.Empty;

    /// <summary>
    /// Unified selection identifier using prefixed format:
    /// - "so:{guid}" for flat-rate ShippingOption
    /// - "dyn:{provider}:{serviceCode}" for dynamic providers
    /// Used for storing selection and submitting to backend.
    /// </summary>
    public string SelectionKey { get; set; } = string.Empty;

    /// <summary>
    /// The carrier service code for dynamic providers (e.g., "FEDEX_GROUND").
    /// Null for flat-rate options.
    /// </summary>
    public string? ServiceCode { get; set; }

    /// <summary>
    /// Estimated delivery date from carrier API (for dynamic providers).
    /// </summary>
    public DateTime? EstimatedDeliveryDate { get; set; }

    /// <summary>
    /// True if this rate is from cache due to carrier API failure.
    /// </summary>
    public bool IsFallbackRate { get; set; }

    /// <summary>
    /// Reason for using fallback rate (e.g., "carrier_api_unavailable").
    /// </summary>
    public string? FallbackReason { get; set; }

    /// <summary>
    /// Whether this shipping option allows customers to select a specific delivery date.
    /// </summary>
    public bool AllowsDeliveryDateSelection { get; set; }

    /// <summary>
    /// Minimum days from order date for delivery (null = no minimum).
    /// </summary>
    public int? MinDeliveryDays { get; set; }

    /// <summary>
    /// Maximum days from order date for delivery (null = no maximum).
    /// </summary>
    public int? MaxDeliveryDays { get; set; }

    /// <summary>
    /// Comma-separated list of allowed days of week (0=Sunday, 6=Saturday).
    /// Null = all days allowed.
    /// </summary>
    public string? AllowedDaysOfWeek { get; set; }

    /// <summary>
    /// Whether the selected delivery date is guaranteed or best effort.
    /// </summary>
    public bool IsDeliveryDateGuaranteed { get; set; }

    /// <summary>
    /// Server-computed earliest selectable delivery date (UTC date, honoring NextDayCutOffTime).
    /// </summary>
    public DateTime? MinDeliveryDate { get; set; }

    /// <summary>
    /// Server-computed latest selectable delivery date (UTC date).
    /// </summary>
    public DateTime? MaxDeliveryDate { get; set; }

    /// <summary>
    /// Optional daily UTC cutoff time (HH:mm) for next-day/earliest delivery.
    /// </summary>
    public string? NextDayCutOffTime { get; set; }

    /// <summary>
    /// True when this option represents Click &amp; Collect local pickup.
    /// </summary>
    public bool IsLocalPickup { get; set; }

    /// <summary>
    /// Warehouse ID for local pickup options.
    /// </summary>
    public Guid? PickupWarehouseId { get; set; }

    /// <summary>
    /// Formatted pickup store address summary.
    /// </summary>
    public string? PickupAddressSummary { get; set; }

    /// <summary>
    /// Customer-facing pickup instructions configured on the warehouse.
    /// </summary>
    public string? PickupInstructions { get; set; }

    /// <summary>
    /// Estimated ready time label (e.g. "Usually ready in 2 hours").
    /// </summary>
    public string? ExpectedReadyTimeLabel { get; set; }

    /// <summary>
    /// Weekly operating hours for the pickup location.
    /// </summary>
    public List<WarehousePickupHoursEntry>? PickupOperatingHours { get; set; }

    /// <summary>
    /// Whether this option/location currently has stock for all items in the basket.
    /// </summary>
    public bool IsAvailable { get; set; } = true;

    /// <summary>
    /// Reason when <see cref="IsAvailable"/> is false.
    /// </summary>
    public string? UnavailableReason { get; set; }

    /// <summary>
    /// True when this pickup location requires backorder capacity for one or more basket items.
    /// </summary>
    public bool HasBackorderedItems { get; set; }
}
