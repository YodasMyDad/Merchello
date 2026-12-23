namespace Merchello.Tests.SqlServer;

/// <summary>
/// The operations that change an order's status and so must lock its invoice first.
/// </summary>
public enum OrderStatusWriter
{
    ProviderStatus,
    ProviderShipment,
    StaffStatus,
    ShipmentCancelled,
    ShipmentDeleted,
    OrderCancelled,
    InvoiceCancelled
}
