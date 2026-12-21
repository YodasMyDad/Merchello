namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Bulk payment capture request for selected orders/invoices with authorized payments.
/// </summary>
public class BulkOrderCaptureDto
{
    public List<Guid> InvoiceIds { get; set; } = [];
}
