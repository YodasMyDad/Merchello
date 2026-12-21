namespace Merchello.Core.Accounting.Services.Parameters;

public class BulkOrderTagsParameters
{
    public List<Guid> InvoiceIds { get; init; } = [];
    public List<string> AddTags { get; init; } = [];
    public List<string> RemoveTags { get; init; } = [];
    public Guid? AuthorId { get; init; }
    public string? AuthorName { get; init; }
}
