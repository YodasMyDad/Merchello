namespace Merchello.Core.GiftCards.Models;

/// <summary>
/// A gift card that was bought and paid for, was not issued by itself, and can be issued by staff.
/// </summary>
public record WaitingGiftCard
{
    /// <summary>The invoice line the card was bought with.</summary>
    public required Guid LineItemId { get; init; }

    /// <summary>Which card of that line. Each one can be issued once.</summary>
    public required int IssuanceIndex { get; init; }

    public string? Name { get; init; }
    public required decimal Amount { get; init; }
    public required string CurrencyCode { get; init; }

    /// <summary>
    /// The refund that may have been for this card. Null when there is none: the card then could not be saved.
    /// </summary>
    public decimal? UnclearRefundAmount { get; init; }
}
