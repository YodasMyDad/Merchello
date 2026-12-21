namespace Merchello.Core.Accounting.Services.Parameters;

public class BulkOrderArchiveParameters
{
    public List<Guid> InvoiceIds { get; init; } = [];
    public bool IsArchived { get; init; } = true;
    public Guid? AuthorId { get; init; }
    public string? AuthorName { get; init; }
}
