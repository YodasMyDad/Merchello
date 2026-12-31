using System.Collections.Generic;

namespace Merchello.Core.Payments.Models;

/// <summary>
/// Request model for initiating a payment.
/// </summary>
public class PaymentRequest
{
    /// <summary>
    /// The invoice ID this payment is for.
    /// </summary>
    public required Guid InvoiceId { get; init; }

    /// <summary>
    /// The payment method alias (e.g., "cards", "cards-elements", "applepay").
    /// Used by providers that support multiple methods to route to the correct flow.
    /// </summary>
    public string? MethodAlias { get; init; }

    /// <summary>
    /// The amount to charge.
    /// </summary>
    public required decimal Amount { get; init; }

    /// <summary>
    /// Currency code (e.g., "GBP", "USD", "EUR").
    /// </summary>
    public required string Currency { get; init; }

    /// <summary>
    /// URL to redirect to after successful payment.
    /// </summary>
    public required string ReturnUrl { get; init; }

    /// <summary>
    /// URL to redirect to if payment is cancelled.
    /// </summary>
    public required string CancelUrl { get; init; }

    /// <summary>
    /// Optional webhook URL for payment notifications.
    /// </summary>
    public string? WebhookUrl { get; init; }

    /// <summary>
    /// Whose record at the provider is used: the customer, when the account holder is signed in. When somebody else saves a
    /// payment method for the renewals of an order, this is the invoice ID, so that they get a record of their own.
    /// </summary>
    public Guid? CustomerId { get; init; }

    /// <summary>
    /// Customer email address (for receipts).
    /// </summary>
    public string? CustomerEmail { get; init; }

    /// <summary>
    /// Customer name.
    /// </summary>
    public string? CustomerName { get; init; }

    /// <summary>
    /// Description of the payment (shown on gateway).
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// Additional metadata to pass to the payment provider.
    /// </summary>
    public Dictionary<string, string>? Metadata { get; init; }

    /// <summary>
    /// Whether to request vaulting during session creation (provider-specific).
    /// </summary>
    public bool SavePaymentMethod { get; init; }

    /// <summary>
    /// The payment goes on without saving when the provider cannot save the method, because only the shopper asked for it.
    /// False when the order needs the saved method, for example for the renewals of a subscription.
    /// </summary>
    public bool IsSavingOptional { get; init; }

    /// <summary>
    /// Indicates this is a test mode request (from backoffice testing).
    /// Providers should use this to generate appropriate test session IDs.
    /// </summary>
    public bool IsTestMode { get; init; }

    /// <summary>
    /// Optional billing address country code (ISO 3166-1 alpha-2, e.g., "GB", "DE", "SE").
    /// </summary>
    public string? BillingCountryCode { get; init; }

    /// <summary>
    /// Optional billing street address line 1.
    /// </summary>
    public string? BillingAddressOne { get; init; }

    /// <summary>
    /// Optional billing street address line 2.
    /// </summary>
    public string? BillingAddressTwo { get; init; }

    /// <summary>
    /// Optional billing city/town.
    /// </summary>
    public string? BillingTownCity { get; init; }

    /// <summary>
    /// Optional billing postal/ZIP code.
    /// </summary>
    public string? BillingPostalCode { get; init; }

    /// <summary>
    /// Optional billing state/province/region code.
    /// </summary>
    public string? BillingRegionCode { get; init; }

    /// <summary>
    /// Optional billing phone number.
    /// </summary>
    public string? BillingPhone { get; init; }

    /// <summary>
    /// Optional shipping address country code (ISO 3166-1 alpha-2).
    /// </summary>
    public string? ShippingCountryCode { get; init; }

    /// <summary>
    /// Optional BCP-47 buyer locale (e.g., "en-GB", "de-DE", "sv-SE").
    /// </summary>
    public string? Locale { get; init; }

    /// <summary>
    /// Optional total tax amount included in <see cref="Amount"/> (in invoice presentment currency).
    /// </summary>
    public decimal? TaxAmount { get; init; }

    /// <summary>
    /// Optional itemized order lines for gateways that require line-level payloads (Klarna, Kustom, Nets Easy, etc.).
    /// </summary>
    public IReadOnlyList<PaymentRequestLineItem>? OrderLines { get; init; }
}
