using Merchello.Core.GiftCards.Models;
using Merchello.Core.Notifications.Base;
using GiftCardEntity = Merchello.Core.GiftCards.Models.GiftCard;

namespace Merchello.Core.Notifications.GiftCard;

public class GiftCardBalanceAdjustedNotification(GiftCardEntity giftCard, GiftCardTransaction transaction) : MerchelloNotification
{
    public GiftCardEntity GiftCard { get; } = giftCard;
    public GiftCardTransaction Transaction { get; } = transaction;
}
