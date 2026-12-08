namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Request DTO for batch-printing one or more orders/invoices.
/// </summary>
public class BatchPrintOrdersDto
{
    public List<Guid> InvoiceIds { get; set; } = [];
    public Guid? TemplateId { get; set; }
    public string? TemplateAlias { get; set; }
    public bool HidePrices { get; set; }
}
