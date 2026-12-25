namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Request to put an order on hold.
/// </summary>
public class PlaceOrderHoldDto
{
    /// <summary>
    /// Why the order must wait. Required, and shown to staff only.
    /// </summary>
    public string Reason { get; set; } = string.Empty;
}
