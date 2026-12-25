namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// A payment in the ledger of <see cref="FakeCardGateway"/>.
/// </summary>
internal sealed class FakeCardPayment
{
    public required string Id { get; init; }

    public required string Key { get; init; }

    public required Guid InvoiceId { get; init; }

    public required decimal Amount { get; init; }

    public string Status { get; set; } = "pending";

    public decimal Refunded { get; set; }
}
