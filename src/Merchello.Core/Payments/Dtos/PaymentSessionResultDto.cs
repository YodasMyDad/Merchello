using System.Text.Json.Serialization;
using Merchello.Core.Payments.Models;

namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Result from payment session creation
/// </summary>
public class PaymentSessionResultDto
{
    /// <summary>
    /// Whether the session was created successfully
    /// </summary>
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    /// <summary>
    /// The invoice ID the payment is for
    /// </summary>
    [JsonPropertyName("invoiceId")]
    public Guid? InvoiceId { get; set; }

    /// <summary>
    /// Session identifier
    /// </summary>
    [JsonPropertyName("sessionId")]
    public string? SessionId { get; set; }

    /// <summary>
    /// How the frontend should handle this payment
    /// </summary>
    [JsonPropertyName("integrationType")]
    public PaymentIntegrationType IntegrationType { get; set; }

    /// <summary>
    /// URL to redirect customer to for payment (Redirect type)
    /// </summary>
    [JsonPropertyName("redirectUrl")]
    public string? RedirectUrl { get; set; }

    /// <summary>
    /// Client token for JS SDK initialization (HostedFields/Widget types)
    /// </summary>
    [JsonPropertyName("clientToken")]
    public string? ClientToken { get; set; }

    /// <summary>
    /// Client secret for Stripe-style integrations
    /// </summary>
    [JsonPropertyName("clientSecret")]
    public string? ClientSecret { get; set; }

    /// <summary>
    /// URL to the payment provider's JavaScript SDK
    /// </summary>
    [JsonPropertyName("javaScriptSdkUrl")]
    public string? JavaScriptSdkUrl { get; set; }

    /// <summary>
    /// SDK configuration object
    /// </summary>
    [JsonPropertyName("sdkConfiguration")]
    public Dictionary<string, object>? SdkConfiguration { get; set; }

    /// <summary>
    /// URL to the payment adapter JavaScript file.
    /// Required for HostedFields and Widget integration types.
    /// </summary>
    [JsonPropertyName("adapterUrl")]
    public string? AdapterUrl { get; set; }

    /// <summary>
    /// The provider alias for adapter registration (e.g., "stripe", "braintree").
    /// </summary>
    [JsonPropertyName("providerAlias")]
    public string? ProviderAlias { get; set; }

    /// <summary>
    /// The method alias within the provider (e.g., "cards", "applepay").
    /// </summary>
    [JsonPropertyName("methodAlias")]
    public string? MethodAlias { get; set; }

    /// <summary>
    /// Form fields for DirectForm type
    /// </summary>
    [JsonPropertyName("formFields")]
    public List<CheckoutFormFieldDto>? FormFields { get; set; }

    /// <summary>
    /// Error message if not successful
    /// </summary>
    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// Checkout translation key for <see cref="ErrorMessage"/>. Null when the message has no translation.
    /// </summary>
    [JsonPropertyName("errorMessageKey")]
    public string? ErrorMessageKey { get; set; }

    /// <summary>
    /// True when <c>payment-session/check</c> must confirm this session before it is charged.
    /// Missing on servers from before that endpoint existed.
    /// </summary>
    [JsonPropertyName("supportsSessionCheck")]
    public bool SupportsSessionCheck { get; set; }

    /// <summary>
    /// Correlation ID for error tracking and support troubleshooting.
    /// Populated when Success is false.
    /// </summary>
    [JsonPropertyName("correlationId")]
    public string? CorrelationId { get; set; }

    /// <summary>
    /// List of items that are no longer available (out of stock or can't ship).
    /// Populated when stock validation fails during checkout.
    /// </summary>
    [JsonPropertyName("unavailableItems")]
    public List<string>? UnavailableItems { get; set; }

    /// <summary>
    /// What the order costs, when it was refused because the page showed another total. Show it, and send it as
    /// <c>orderTotalShown</c> when the shopper pays again.
    /// </summary>
    [JsonPropertyName("orderTotal")]
    public decimal? OrderTotal { get; set; }

    /// <summary>
    /// The currency of <see cref="OrderTotal"/>. Send it as <c>orderCurrencyShown</c>.
    /// </summary>
    [JsonPropertyName("orderCurrency")]
    public string? OrderCurrency { get; set; }

    /// <summary>
    /// <see cref="OrderTotal"/> as text, with its currency.
    /// </summary>
    [JsonPropertyName("formattedTotal")]
    public string? FormattedTotal { get; set; }
}
