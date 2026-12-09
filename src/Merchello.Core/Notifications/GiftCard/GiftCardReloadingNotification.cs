using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.GiftCard;

public class GiftCardReloadingNotification(Core.GiftCards.Models.GiftCard giftCard, decimal amount)
    : MerchelloCancelableNotification<Core.GiftCards.Models.GiftCard>(giftCard)
{
    public Core.GiftCards.Models.GiftCard GiftCard => Entity;
    public decimal Amount { get; } = amount;
}
