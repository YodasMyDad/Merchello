namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Bulk cancel request for selected orders/invoices.
/// </summary>
public class BulkOrderCancelDto
{
    public List<Guid> InvoiceIds { get; set; } = [];
    public string Reason { get; set; } = string.Empty;
}
