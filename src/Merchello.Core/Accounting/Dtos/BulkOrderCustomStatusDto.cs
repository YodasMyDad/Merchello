namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Bulk assign/clear custom order status request for selected orders/invoices.
/// </summary>
public class BulkOrderCustomStatusDto
{
    public List<Guid> InvoiceIds { get; set; } = [];
    public Guid? CustomOrderStatusId { get; set; }
    public bool SyncMappedOrderStatus { get; set; } = true;
}
