namespace Merchello.Automate.Actions.Payments;

public sealed class CreatePaymentLinkActionOutput
{
    public Guid InvoiceId { get; init; }
    public string PaymentUrl { get; init; } = string.Empty;
    public string? ProviderLinkId { get; init; }
    public string ProviderAlias { get; init; } = string.Empty;
    public string? ProviderDisplayName { get; init; }
    public decimal? Amount { get; init; }
    public string? CurrencyCode { get; init; }
    public DateTime? CreatedAtUtc { get; init; }
}
