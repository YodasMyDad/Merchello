namespace Merchello.Core.Payments.Services.Parameters;

/// <summary>
/// Parameters for creating a payment session
/// </summary>
public class CreatePaymentSessionParameters
{
    /// <summary>
    /// The invoice ID to pay
    /// </summary>
    public required Guid InvoiceId { get; init; }

    /// <summary>
    /// The payment provider alias to use (e.g., "stripe", "braintree")
    /// </summary>
    public required string ProviderAlias { get; init; }

    /// <summary>
    /// The payment method alias within the provider (e.g., "cards", "applepay").
    /// Optional - if not specified, uses the provider's default method.
    /// </summary>
    public string? MethodAlias { get; init; }

    /// <summary>
    /// URL to redirect to after successful payment
    /// </summary>
    public required string ReturnUrl { get; init; }

    /// <summary>
    /// URL to redirect to if payment is cancelled
    /// </summary>
    public required string CancelUrl { get; init; }

    /// <summary>
    /// Optional webhook URL for providers that accept per-payment callback URLs (e.g., Mollie, Quickpay).
    /// When omitted, Merchello derives it from ReturnUrl origin + provider WebhookPath.
    /// </summary>
    public string? WebhookUrl { get; init; }

    /// <summary>
    /// Whether to request vaulting during payment session creation (provider-specific).
    /// </summary>
    public bool SavePaymentMethod { get; init; }

    /// <summary>
    /// The payment goes on without saving when the provider cannot save the method, because only the shopper asked for it.
    /// False when the order needs the saved method, for example for the renewals of a subscription.
    /// </summary>
    public bool IsSavingOptional { get; init; }

    /// <summary>
    /// The signed-in member's own customer. Only when it is the customer of the invoice does the provider use what it
    /// keeps for that customer. Without it, a payment method can be saved for the renewals of this order only.
    /// </summary>
    public Guid? SignedInCustomerId { get; init; }

    /// <summary>
    /// Customer email address (for receipts and pre-filling provider checkout pages).
    /// </summary>
    public string? CustomerEmail { get; init; }

    /// <summary>
    /// Customer name.
    /// </summary>
    public string? CustomerName { get; init; }

    /// <summary>
    /// Optional explicit payment amount override (used for split-tender checkout where gift cards
    /// cover part of the invoice and the primary gateway charges only the remaining balance due).
    /// When null, defaults to remaining invoice balance due (or invoice.Total if unpaid).
    /// </summary>
    public decimal? AmountOverride { get; init; }
}
