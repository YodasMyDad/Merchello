namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Bulk fulfill request for selected orders/invoices.
/// </summary>
public class BulkOrderFulfillDto
{
    public List<Guid> InvoiceIds { get; set; } = [];
    public string? Carrier { get; set; }
    public bool MarkAsShipped { get; set; } = true;
}
