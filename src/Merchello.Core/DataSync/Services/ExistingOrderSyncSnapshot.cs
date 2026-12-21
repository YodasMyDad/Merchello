using Merchello.Core.Accounting.Models;
using Merchello.Core.Shipping.Models;

namespace Merchello.Core.DataSync.Services;

internal sealed record ExistingOrderSyncSnapshot(
    Guid InvoiceId,
    string InvoiceNumber,
    bool IsImported,
    bool IsCancelled,
    decimal Total,
    OrderStatus? PrimaryOrderStatus,
    bool HasOrders,
    bool HasShipments,
    ShipmentStatus? PrimaryShipmentStatus,
    string? PrimaryTrackingNumber,
    string? PrimaryTrackingUrl,
    string? PrimaryCarrier,
    decimal ExistingPaidTotal,
    decimal ExistingRefundedTotal,
    bool HasSuccessfulPayment,
    IReadOnlyList<string>? ExistingTrackingNumbers = null,
    int ExistingShipmentCount = 0,
    bool HasUndeliveredShipments = false,
    IReadOnlyList<string>? ExistingExternalFulfillmentIds = null);
