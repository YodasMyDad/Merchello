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
    /// Amount of the refund, when the provider reported it. Finds a refund that was recorded without the provider's ID.
    /// </summary>
    public decimal? Amount { get; init; }

    /// <summary>
    /// Invoice named by the provider, for gateways whose payment reference differs from the stored transaction ID.
    /// </summary>
    public Guid? InvoiceId { get; init; }

    /// <summary>
    /// The gateway ended the refund without saying whether the money went back. The refund keeps counting as made, and
    /// staff are asked to check it.
    /// </summary>
    public bool IsOutcomeUnknown { get; init; }

    /// <summary>
    /// The gateway's own ID of the event, when it has one. The same event is then recognised when it comes again.
    /// </summary>
    public string? WebhookEventId { get; init; }

    /// <summary>
    /// Failure reason reported by the provider.
    /// </summary>
    public string? Reason { get; init; }
}
