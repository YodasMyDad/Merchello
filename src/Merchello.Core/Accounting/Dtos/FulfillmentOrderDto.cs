using Merchello.Core.Accounting.Models;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Models;

namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Fulfillment order (warehouse-level order)
/// </summary>
public class FulfillmentOrderDto
{
    public Guid Id { get; set; }
    public Guid WarehouseId { get; set; }
    public string? WarehouseName { get; set; }
    public OrderStatus Status { get; set; }

    /// <summary>
    /// Human-readable status label (e.g., "Pending", "Shipped").
    /// Calculated by backend to avoid frontend logic duplication.
    /// </summary>
    public string StatusLabel { get; set; } = string.Empty;

    /// <summary>
    /// CSS class for status badge styling (e.g., "unfulfilled", "shipped", "cancelled").
    /// Calculated by backend to avoid frontend logic duplication.
    /// </summary>
    public string StatusCssClass { get; set; } = string.Empty;

    public List<LineItemDto> LineItems { get; set; } = [];
    public List<ShipmentDto> Shipments { get; set; } = [];
    public ShipmentType FulfillmentType { get; set; } = ShipmentType.Parcel;
    public bool IsLocalPickup { get; set; }
    public string? PickupAddressSummary { get; set; }
    public string? PickupInstructions { get; set; }
    public string? ExpectedReadyTimeLabel { get; set; }
    public string DeliveryMethod { get; set; } = string.Empty;
    public decimal ShippingCost { get; set; }

    // Fulfilment Provider Information

    /// <summary>
    /// Provider key (e.g., "shipbob", "shipmonk"). Null if manual fulfilment.
    /// </summary>
    public string? FulfilmentProviderKey { get; set; }

    /// <summary>
    /// Provider display name (e.g., "ShipBob", "ShipMonk"). Null if manual fulfilment.
    /// </summary>
    public string? FulfilmentProviderName { get; set; }

    /// <summary>
    /// 3PL's order reference (e.g., "SB-12345"). Null if not yet submitted or manual fulfilment.
    /// </summary>
    public string? FulfilmentProviderReference { get; set; }

    /// <summary>
    /// When the order was submitted to the fulfilment provider.
    /// </summary>
    public DateTime? FulfilmentSubmittedAt { get; set; }

    /// <summary>
    /// Error message if fulfilment submission failed.
    /// </summary>
    public string? FulfilmentErrorMessage { get; set; }

    /// <summary>
    /// Number of fulfilment submission retry attempts.
    /// </summary>
    public int FulfilmentRetryCount { get; set; }

    /// <summary>
    /// Supplier Direct submission trigger for this order context ("OnPaid", "ExplicitRelease"), null for non-Supplier Direct.
    /// </summary>
    public string? SupplierDirectSubmissionTrigger { get; set; }

    /// <summary>
    /// Whether this individual order has remaining shippable items and can be fulfilled.
    /// </summary>
    public bool CanFulfill { get; set; }

    /// <summary>
    /// Whether this order can be explicitly released to Supplier Direct now.
    /// </summary>
    public bool CanReleaseSupplierDirect { get; set; }

    /// <summary>
    /// Whether this order's failed fulfilment submission can be retried.
    /// </summary>
    public bool CanRetryFulfilment { get; set; }

    /// <summary>
    /// Whether the provider may already have this order although no reference was saved. Sending it again needs a person's
    /// confirmation that the provider does not have it.
    /// </summary>
    public bool FulfilmentNeedsConfirmation { get; set; }

    /// <summary>
    /// Latest provider-reported fulfilment status from webhooks/polling.
    /// </summary>
    public string? FulfilmentProviderStatus { get; set; }

    /// <summary>
    /// Timestamp when the provider status was last updated.
    /// </summary>
    public DateTime? FulfilmentStatusUpdatedAt { get; set; }

    /// <summary>
    /// Optional merchant-defined custom order sub-status ID.
    /// </summary>
    public Guid? CustomOrderStatusId { get; set; }

    /// <summary>
    /// Optional merchant-defined custom order sub-status alias.
    /// </summary>
    public string? CustomOrderStatusAlias { get; set; }

    /// <summary>
    /// Optional merchant-defined custom order sub-status display name.
    /// </summary>
    public string? CustomOrderStatusName { get; set; }

    /// <summary>
    /// Optional merchant-defined custom order sub-status badge hex color.
    /// </summary>
    public string? CustomOrderStatusColorHex { get; set; }

    /// <summary>
    /// Why the order is on hold and what releasing it does. Null when it is not on hold. Only filled on the order detail.
    /// </summary>
    public OrderHoldDto? Hold { get; set; }

    /// <summary>
    /// Whether staff can put this order on hold. Also true for a hold that would otherwise end by itself.
    /// </summary>
    public bool CanPlaceHold { get; set; }
}
