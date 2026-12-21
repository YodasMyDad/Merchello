namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Bulk archive/unarchive request for selected orders/invoices.
/// </summary>
public class BulkOrderArchiveDto
{
    public List<Guid> InvoiceIds { get; set; } = [];
    public bool IsArchived { get; set; } = true;
}
