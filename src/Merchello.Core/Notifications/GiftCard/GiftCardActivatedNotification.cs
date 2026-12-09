using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.GiftCard;

public class GiftCardActivatedNotification(Core.GiftCards.Models.GiftCard giftCard) : MerchelloNotification
{
    public Core.GiftCards.Models.GiftCard GiftCard { get; } = giftCard;
}
