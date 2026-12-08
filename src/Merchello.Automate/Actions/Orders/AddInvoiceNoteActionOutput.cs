namespace Merchello.Automate.Actions.Orders;

public sealed class AddInvoiceNoteActionOutput
{
    public Guid InvoiceId { get; init; }
    public string Text { get; init; } = string.Empty;
    public bool VisibleToCustomer { get; init; }
    public string AuthorName { get; init; } = string.Empty;
    public DateTime DateCreatedUtc { get; init; }
}
