using Merchello.Core.Fulfilment;

namespace Merchello.Core.Fulfilment.Services.Parameters;

/// <summary>
/// Parameters for trigger-aware fulfilment order submission.
/// </summary>
public class SubmitFulfilmentOrderParameters
{
    /// <summary>
    /// Order to submit.
    /// </summary>
    public required Guid OrderId { get; set; }

    /// <summary>
    /// Source workflow requesting submission.
    /// </summary>
    public required FulfilmentSubmissionSource Source { get; set; }

    /// <summary>
    /// Whether to enforce invoice paid status before submission.
    /// </summary>
    public bool RequirePaidInvoice { get; set; }

    /// <summary>
    /// Set only after a person checked with the provider that it does not have the order. Without it, an order that may
    /// already be there is refused.
    /// </summary>
    public bool IsConfirmedNotReceived { get; init; }

    /// <summary>
    /// Set when nobody asked for it at this moment. An explicit release of an order that already has a shipment is then
    /// refused, because the provider could send the same goods again. A paid order that was refunded in full since then
    /// tells staff that it was not sent. They can still send both themselves.
    /// </summary>
    public bool IsAutomatic { get; init; }
}
