namespace Merchello.Core.Accounting.Services.Parameters;

public class DuplicateOrderToDraftParameters
{
    public required Guid InvoiceId { get; init; }
    public Guid? AuthorId { get; init; }
    public string? AuthorName { get; init; }
}
