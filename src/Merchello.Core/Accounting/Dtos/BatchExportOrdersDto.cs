using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Request DTO for batch-exporting one or more orders/invoices.
/// </summary>
public class BatchExportOrdersDto
{
    public List<Guid> InvoiceIds { get; set; } = [];
    public Guid? TemplateId { get; set; }
    public string? TemplateAlias { get; set; }
    public DocumentOutputFormat? FormatOverride { get; set; }
}
