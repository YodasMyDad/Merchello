namespace Merchello.Core.Accounting.Services.Parameters;

public class BulkOrderFulfillParameters
{
    public List<Guid> InvoiceIds { get; init; } = [];
    public string? Carrier { get; init; }
    public bool MarkAsShipped { get; init; } = true;
    public Guid? AuthorId { get; init; }
    public string? AuthorName { get; init; }
}
