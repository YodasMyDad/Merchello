using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Services.Parameters;

/// <summary>
/// Parameters for releasing an order that is on hold.
/// </summary>
public class ReleaseOrderHoldParameters
{
    /// <summary>
    /// The order to release.
    /// </summary>
    public required Guid OrderId { get; init; }

    /// <summary>
    /// The hold the person looked at (<see cref="OrderHold.Version"/>). Any other hold is left alone.
    /// </summary>
    public required string HoldVersion { get; init; }

    /// <summary>
    /// The warnings the person was shown. A warning that is not in this list stops the release.
    /// </summary>
    public IReadOnlyCollection<OrderHoldWarning> AcknowledgedWarnings { get; init; } = [];

    /// <summary>
    /// Why the order is released. Saved on the invoice timeline for staff.
    /// </summary>
    public required string Reason { get; init; }

    /// <summary>
    /// The status to give the order instead of <see cref="OrderHold.ReleaseStatus"/>.
    /// </summary>
    public OrderStatus? NewStatus { get; init; }

    /// <summary>
    /// Optional reason for the new status that may leave the Backoffice: customers can get it by email, and suppliers,
    /// fulfilment providers and webhooks receive it. <see cref="Reason"/> never does.
    /// </summary>
    public string? PublicReason { get; init; }

    /// <summary>
    /// The user who releases the order.
    /// </summary>
    public Guid? AuthorId { get; init; }

    /// <summary>
    /// The name of the user who releases the order.
    /// </summary>
    public string? AuthorName { get; init; }
}
