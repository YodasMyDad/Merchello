namespace Merchello.Core.Payments.Services.Parameters;

/// <summary>
/// Parameters for reconciling an inbound webhook reporting that an accepted refund did not reach the customer.
/// </summary>
public class RecordWebhookRefundFailureParameters
{
    /// <summary>
    /// Payment provider alias (e.g., "truelayer", "stripe").
    /// </summary>
    public required string ProviderAlias { get; init; }

    /// <summary>
    /// Refund transaction ID reported by the provider.
    /// </summary>
    public required string RefundTransactionId { get; init; }

    /// <summary>
    /// Original payment transaction ID the refund was issued against.
    /// </summary>
    public string? OriginalTransactionId { get; init; }

    /// <summary>
    /// Invoice named by the provider, for gateways whose payment reference differs from the stored transaction ID.
    /// </summary>
    public Guid? InvoiceId { get; init; }

    /// <summary>
    /// Failure reason reported by the provider.
    /// </summary>
    public string? Reason { get; init; }
}
