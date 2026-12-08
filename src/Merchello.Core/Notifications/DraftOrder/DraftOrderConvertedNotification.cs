using Merchello.Core.Notifications.Base;
using DraftOrderEntity = Merchello.Core.DraftOrders.Models.DraftOrder;

namespace Merchello.Core.Notifications.DraftOrder;

public class DraftOrderConvertedNotification(DraftOrderEntity draftOrder, Guid invoiceId, string invoiceNumber) : MerchelloNotification
{
    public DraftOrderEntity DraftOrder { get; } = draftOrder;
    public Guid InvoiceId { get; } = invoiceId;
    public string InvoiceNumber { get; } = invoiceNumber;
}
