namespace Merchello.Core.Accounting.Services.Parameters;

/// <summary>
/// Parameters for putting an order on hold by hand.
/// </summary>
public class PlaceOrderHoldParameters
{
    /// <summary>
    /// The order to put on hold.
    /// </summary>
    public required Guid OrderId { get; init; }

    /// <summary>
    /// Why the order must wait. Shown to staff with the hold and saved on the invoice timeline.
    /// </summary>
    public required string Reason { get; init; }

    /// <summary>
    /// The user who places the hold.
    /// </summary>
    public Guid? AuthorId { get; init; }

    /// <summary>
    /// The name of the user who places the hold.
    /// </summary>
    public string? AuthorName { get; init; }
}
