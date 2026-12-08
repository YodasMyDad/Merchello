using Merchello.Core.Notifications.Base;
using DraftOrderEntity = Merchello.Core.DraftOrders.Models.DraftOrder;

namespace Merchello.Core.Notifications.DraftOrder;

public class DraftOrderCreatedNotification(DraftOrderEntity draftOrder) : MerchelloNotification
{
    public DraftOrderEntity DraftOrder { get; } = draftOrder;
}
