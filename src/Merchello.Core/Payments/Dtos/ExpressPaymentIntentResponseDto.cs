namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Response from creating a PaymentIntent for express checkout.
/// </summary>
public class ExpressPaymentIntentResponseDto
{
    /// <summary>
    /// Whether the PaymentIntent was created successfully.
    /// </summary>
    public bool Success { get; set; }

    /// <summary>
    /// Error message if creation failed.
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// The localisation key of <see cref="ErrorMessage"/>, when it has one.
    /// </summary>
    public string? ErrorMessageKey { get; set; }

    /// <summary>
    /// The new total, when the payment was refused because the wallet showed less.
    /// </summary>
    public string? FormattedTotal { get; set; }

    /// <summary>
    /// The amount of <see cref="FormattedTotal"/>, in <see cref="Currency"/>. Show it in the wallet before the shopper
    /// pays again.
    /// </summary>
    public decimal? Total { get; set; }

    /// <summary>
    /// The order this payment is for. Only set when the request had
    /// <see cref="ExpressPaymentIntentRequestDto.CustomerData"/>.
    /// </summary>
    public Guid? InvoiceId { get; set; }

    /// <summary>
    /// What the payment charges, in <see cref="Currency"/>. It can be less than the wallet showed.
    /// </summary>
    public decimal? Amount { get; set; }

    /// <summary>
    /// The currency (ISO 4217) of <see cref="Amount"/> or <see cref="Total"/>.
    /// </summary>
    public string? Currency { get; set; }

    /// <summary>
    /// The client secret for confirming the payment.
    /// </summary>
    public string? ClientSecret { get; set; }

    /// <summary>
    /// The PaymentIntent ID for tracking.
    /// </summary>
    public string? PaymentIntentId { get; set; }

    /// <summary>
    /// The provider order ID (e.g., PayPal Order ID) for order-based express providers.
    /// </summary>
    public string? OrderId { get; set; }

    /// <summary>
    /// Correlation ID for error tracking and support troubleshooting.
    /// Populated when Success is false.
    /// </summary>
    public string? CorrelationId { get; set; }
}
