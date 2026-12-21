namespace Merchello.Core.Accounting.Services.Parameters;

public class BulkOrderCustomStatusParameters
{
    public List<Guid> InvoiceIds { get; init; } = [];
    public Guid? CustomOrderStatusId { get; init; }
    public bool SyncMappedOrderStatus { get; init; } = true;
    public Guid? AuthorId { get; init; }
    public string? AuthorName { get; init; }
}
