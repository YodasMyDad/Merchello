namespace Merchello.Automate.Actions.Payments;

public sealed class VoidAuthorizationActionOutput
{
    public Guid PaymentId { get; init; }
    public Guid InvoiceId { get; init; }
    public string? TransactionId { get; init; }
    public string? Reason { get; init; }
    public DateTime VoidedAtUtc { get; init; }
}
