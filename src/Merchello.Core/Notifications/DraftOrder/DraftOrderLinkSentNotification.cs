using Merchello.Core.Notifications.Base;
using DraftOrderEntity = Merchello.Core.DraftOrders.Models.DraftOrder;

namespace Merchello.Core.Notifications.DraftOrder;

public class DraftOrderLinkSentNotification(DraftOrderEntity draftOrder, string paymentLinkUrl, DateTime? expiresAtUtc) : MerchelloNotification
{
    public DraftOrderEntity DraftOrder { get; } = draftOrder;
    public string PaymentLinkUrl { get; } = paymentLinkUrl;
    public DateTime? ExpiresAtUtc { get; } = expiresAtUtc;
}
