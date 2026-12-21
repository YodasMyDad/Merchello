namespace Merchello.Core.Accounting.Services.Parameters;

public class SetInvoiceArchivedParameters
{
    public required Guid InvoiceId { get; init; }
    public bool IsArchived { get; init; } = true;
    public Guid? AuthorId { get; init; }
    public string? AuthorName { get; init; }
}
