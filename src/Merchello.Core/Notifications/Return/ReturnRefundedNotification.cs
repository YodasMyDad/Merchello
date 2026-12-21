using Merchello.Core.Notifications.Base;
using GiftCardEntity = Merchello.Core.GiftCards.Models.GiftCard;
using PaymentEntity = Merchello.Core.Accounting.Models.Payment;
using ReturnEntity = Merchello.Core.Returns.Models.Return;

namespace Merchello.Core.Notifications.Return;

/// <summary>
/// Published after a return refund, store credit, or exchange settlement has been completed.
/// </summary>
public class ReturnRefundedNotification(
    ReturnEntity returnEntity,
    decimal refundAmount,
    PaymentEntity? refundPayment = null,
    GiftCardEntity? giftCard = null) : MerchelloNotification
{
    public ReturnEntity Return { get; } = returnEntity;

    public decimal RefundAmount { get; } = refundAmount;

    public PaymentEntity? RefundPayment { get; } = refundPayment;

    public GiftCardEntity? GiftCard { get; } = giftCard;
}
