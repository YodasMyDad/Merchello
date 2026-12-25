namespace Merchello.Core.GiftCards.Services;

/// <summary>
/// How many cards of one invoice line a refund was for.
/// </summary>
/// <param name="Certain">At least this many were refunded.</param>
/// <param name="Possible">At most this many were refunded.</param>
internal readonly record struct RefundedGiftCardUnits(int Certain, int Possible);
