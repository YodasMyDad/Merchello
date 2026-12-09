namespace Merchello.Automate.Actions.Orders;

public sealed class SearchInvoicesActionOutput
{
    public int TotalCount { get; init; }
    public int ReturnedCount { get; init; }
    public bool HasMore { get; init; }
    public IReadOnlyList<AutomateInvoiceSearchItem> Invoices { get; init; } = [];
}
