using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.GiftCard;

public class GiftCardRedeemingNotification(Core.GiftCards.Models.GiftCard giftCard, decimal amount, Guid? invoiceId)
    : MerchelloCancelableNotification<Core.GiftCards.Models.GiftCard>(giftCard)
{
    public Core.GiftCards.Models.GiftCard GiftCard => Entity;
    public decimal Amount { get; } = amount;
    public Guid? InvoiceId { get; } = invoiceId;
}
