namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Request payload for saving checkout order notes, delivery instructions, and gift options.
/// </summary>
public class SaveOrderNotesRequestDto
{
    public string? CustomerNote { get; set; }
    public string? DeliveryInstructions { get; set; }
    public bool IsGift { get; set; }
    public string? GiftMessage { get; set; }
}
