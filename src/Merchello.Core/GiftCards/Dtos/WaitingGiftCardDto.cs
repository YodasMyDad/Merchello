namespace Merchello.Core.GiftCards.Dtos;

/// <summary>
/// A gift card that was bought and paid for, was not issued by itself, and can be issued by staff.
/// </summary>
public class WaitingGiftCardDto
{
    public Guid LineItemId { get; set; }
    public int IssuanceIndex { get; set; }
    public string? Name { get; set; }
    public decimal Amount { get; set; }
    public string CurrencyCode { get; set; } = string.Empty;

    /// <summary>The refund that may have been for this card. Null when the card could not be saved.</summary>
    public decimal? UnclearRefundAmount { get; set; }
}
