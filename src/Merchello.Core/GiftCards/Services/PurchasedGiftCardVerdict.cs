namespace Merchello.Core.GiftCards.Services;

/// <summary>
/// What <see cref="PurchasedGiftCardReview"/> decided about one issued gift card.
/// </summary>
internal enum PurchasedGiftCardVerdict
{
    /// <summary>The store kept the money for the card. Nothing changes, also not for a card that staff suspended.</summary>
    Keep,

    /// <summary>The store kept the money, and only the dispute that has ended keeps the card suspended.</summary>
    Release,

    /// <summary>The money that went back may have been for the card. Staff decide, and until then nobody can use it.</summary>
    Unclear,

    /// <summary>The money for the card went back.</summary>
    Refunded
}
