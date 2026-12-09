using Merchello.Core.Notifications.Base;
using GiftCardEntity = Merchello.Core.GiftCards.Models.GiftCard;

namespace Merchello.Core.Notifications.GiftCard;

public class GiftCardCreatingNotification(GiftCardEntity giftCard) : MerchelloCancelableNotification<GiftCardEntity>(giftCard)
{
    public GiftCardEntity GiftCard => Entity;
}
