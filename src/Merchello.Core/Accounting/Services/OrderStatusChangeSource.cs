namespace Merchello.Core.Accounting.Services;

/// <summary>
/// What changed an order's status outside the central status update in the invoice service.
/// </summary>
internal enum OrderStatusChangeSource
{
    /// <summary>A status the fulfilment provider reported.</summary>
    FulfilmentStatus,

    /// <summary>The order was sent to the fulfilment provider, or the provider refused it.</summary>
    FulfilmentSubmission,

    /// <summary>The order could not be sent: something failed on our side each time, before the provider was asked.</summary>
    FulfilmentNotSent,

    /// <summary>A shipment was created, changed or removed, by staff or by the fulfilment provider.</summary>
    Shipment,

    /// <summary>An unpaid checkout invoice expired.</summary>
    Expiry,

    /// <summary>The shopper started a newer checkout attempt.</summary>
    Superseded,

    /// <summary>Staff changed the draft order whose payment link the shopper had opened, or made the order themselves.</summary>
    DraftOrderChanged,

    /// <summary>An imported order was imported again from the store it came from.</summary>
    Resync,

    /// <summary>A payment came in for a cancelled order, or a second one for the same basket. The order waits for staff.</summary>
    LatePayment
}
