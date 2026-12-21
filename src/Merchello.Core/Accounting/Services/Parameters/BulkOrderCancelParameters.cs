namespace Merchello.Core.Accounting.Services.Parameters;

public class BulkOrderCancelParameters
{
    public List<Guid> InvoiceIds { get; init; } = [];
    public required string Reason { get; init; }
    public Guid? AuthorId { get; init; }
    public string? AuthorName { get; init; }
}
