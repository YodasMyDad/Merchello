namespace Merchello.Core.GiftCards.Dtos;

/// <summary>
/// The full code of a gift card. Whoever has it can spend the card.
/// </summary>
public class GiftCardCodeDto
{
    public string Code { get; set; } = string.Empty;

    /// <summary>
    /// The number printed on a physical card, when it has one.
    /// </summary>
    public string? PhysicalCardNumber { get; set; }
}
