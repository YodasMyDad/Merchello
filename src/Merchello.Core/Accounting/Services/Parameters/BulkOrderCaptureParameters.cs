namespace Merchello.Core.Accounting.Services.Parameters;

public class BulkOrderCaptureParameters
{
    public List<Guid> InvoiceIds { get; init; } = [];
    public Guid? AuthorId { get; init; }
    public string? AuthorName { get; init; }
}
