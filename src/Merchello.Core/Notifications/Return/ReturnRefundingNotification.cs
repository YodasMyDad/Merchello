using Merchello.Core.Notifications.Base;
using ReturnEntity = Merchello.Core.Returns.Models.Return;

namespace Merchello.Core.Notifications.Return;

/// <summary>
/// Published before a return refund, store credit, or exchange settlement is processed.
/// </summary>
public class ReturnRefundingNotification(ReturnEntity returnEntity, decimal refundAmount)
    : MerchelloCancelableNotification<ReturnEntity>(returnEntity)
{
    public ReturnEntity Return => Entity;

    public decimal RefundAmount { get; } = refundAmount;
}
