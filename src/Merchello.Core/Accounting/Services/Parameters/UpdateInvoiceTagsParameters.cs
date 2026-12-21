namespace Merchello.Core.Accounting.Services.Parameters;

public class UpdateInvoiceTagsParameters
{
    public required Guid InvoiceId { get; init; }
    public List<string> Tags { get; init; } = [];
    public Guid? AuthorId { get; init; }
    public string? AuthorName { get; init; }
}
