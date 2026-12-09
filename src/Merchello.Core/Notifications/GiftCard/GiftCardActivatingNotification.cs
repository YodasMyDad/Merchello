using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.GiftCard;

public class GiftCardActivatingNotification(Core.GiftCards.Models.GiftCard giftCard) : MerchelloCancelableNotification<Core.GiftCards.Models.GiftCard>(giftCard)
{
    public Core.GiftCards.Models.GiftCard GiftCard => Entity;
}
