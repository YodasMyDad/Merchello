namespace Merchello.Automate.Actions.Orders;

public sealed class CancelInvoiceActionOutput
{
    public Guid InvoiceId { get; init; }
    public int CancelledOrderCount { get; init; }
    public string Reason { get; init; } = string.Empty;
}
