namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Bulk add/remove tags request for selected orders/invoices.
/// </summary>
public class BulkOrderTagsDto
{
    public List<Guid> InvoiceIds { get; set; } = [];
    public List<string> AddTags { get; set; } = [];
    public List<string> RemoveTags { get; set; } = [];
}
