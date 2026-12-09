using Merchello.Core.Notifications.Base;
using GiftCardEntity = Merchello.Core.GiftCards.Models.GiftCard;

namespace Merchello.Core.Notifications.GiftCard;

public class GiftCardCancelledNotification(GiftCardEntity giftCard, string? reason) : MerchelloNotification
{
    public GiftCardEntity GiftCard { get; } = giftCard;
    public string? Reason { get; } = reason;
}
