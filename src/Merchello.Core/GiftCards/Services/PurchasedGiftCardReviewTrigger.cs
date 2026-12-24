namespace Merchello.Core.GiftCards.Services;

/// <summary>
/// What happened to an invoice, so that its issued gift cards are looked at again.
/// </summary>
internal enum PurchasedGiftCardReviewTrigger
{
    Refund,
    OrderCancelled,
    InvoiceCancelled,
    DisputeWon,
    DisputeLost
}
