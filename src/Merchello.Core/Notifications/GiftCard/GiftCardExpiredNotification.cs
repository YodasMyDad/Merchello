using Merchello.Core.Notifications.Base;
using GiftCardEntity = Merchello.Core.GiftCards.Models.GiftCard;

namespace Merchello.Core.Notifications.GiftCard;

public class GiftCardExpiredNotification(GiftCardEntity giftCard, decimal expiredBalance) : MerchelloNotification
{
    public GiftCardEntity GiftCard { get; } = giftCard;
    public decimal ExpiredBalance { get; } = expiredBalance;
}
