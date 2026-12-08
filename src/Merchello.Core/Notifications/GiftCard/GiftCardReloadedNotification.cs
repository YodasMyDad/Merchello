using Merchello.Core.GiftCards.Models;
using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.GiftCard;

public class GiftCardReloadedNotification(Core.GiftCards.Models.GiftCard giftCard, GiftCardTransaction transaction) : MerchelloNotification
{
    public Core.GiftCards.Models.GiftCard GiftCard { get; } = giftCard;
    public GiftCardTransaction Transaction { get; } = transaction;
}
