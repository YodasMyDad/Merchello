using Merchello.Core.Notifications.Base;
using Merchello.Core.Shipping.Models;

namespace Merchello.Core.Notifications.Shipment;

/// <summary>
/// Published after a shipment has been created successfully.
/// </summary>
public class ShipmentCreatedNotification(Shipping.Models.Shipment shipment) : MerchelloNotification
{
    /// <summary>
    /// Gets the shipment that was created.
    /// </summary>
    public Shipping.Models.Shipment Shipment { get; } = shipment;

    /// <summary>
    /// Whether handlers must not send the customer a message about this shipment. False by default. Merchello sets it when
    /// a fulfilment provider cancels a parcel, or reports one that is no longer news for the customer.
    /// </summary>
    public bool SuppressCustomerMessages { get; init; }
}
