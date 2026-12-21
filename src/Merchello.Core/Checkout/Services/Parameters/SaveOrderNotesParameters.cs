using Merchello.Core.Checkout.Models;

namespace Merchello.Core.Checkout.Services.Parameters;

/// <summary>
/// Parameters for persisting customer order notes, delivery instructions, and gift options
/// onto the active basket, checkout session, and any still-unpaid checkout invoice.
/// </summary>
public class SaveOrderNotesParameters
{
    public required Basket Basket { get; init; }
    public string? CustomerNote { get; init; }
    public string? DeliveryInstructions { get; init; }
    public bool IsGift { get; init; }
    public string? GiftMessage { get; init; }
}
