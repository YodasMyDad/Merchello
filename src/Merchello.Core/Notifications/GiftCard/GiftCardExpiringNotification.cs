using Merchello.Core.Notifications.Base;
using GiftCardEntity = Merchello.Core.GiftCards.Models.GiftCard;

namespace Merchello.Core.Notifications.GiftCard;

public class GiftCardExpiringNotification(GiftCardEntity giftCard, int daysUntilExpiry) : MerchelloNotification
{
    public GiftCardEntity GiftCard { get; } = giftCard;
    public int DaysUntilExpiry { get; } = daysUntilExpiry;
}
