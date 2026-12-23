using System.Text.Json.Serialization;
using Merchello.Core.Payments.Models;

namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Payment method available for checkout.
/// Represents a specific payment method from a provider (e.g., Stripe Cards, Stripe Apple Pay).
/// </summary>
public class PaymentMethodDto
{
    /// <summary>
    /// The provider alias (e.g., "stripe", "braintree").
    /// </summary>
    [JsonPropertyName("providerAlias")]
    public required string ProviderAlias { get; set; }

    /// <summary>
    /// The method alias within the provider (e.g., "cards", "applepay", "paypal").
    /// </summary>
    [JsonPropertyName("methodAlias")]
    public required string MethodAlias { get; set; }

    /// <summary>
    /// Display name shown to customers.
    /// </summary>
    [JsonPropertyName("displayName")]
    public required string DisplayName { get; set; }

    /// <summary>
    /// Icon identifier for the payment method in admin UI (e.g., "icon-credit-card").
    /// </summary>
    [JsonPropertyName("icon")]
    public string? Icon { get; set; }

    /// <summary>
    /// Icon HTML/SVG markup for the payment method in admin UI.
    /// </summary>
    [JsonPropertyName("iconHtml")]
    public string? IconHtml { get; set; }

    /// <summary>
    /// Icon HTML/SVG markup for the payment method in customer checkout.
    /// Separate from Icon/IconHtml which are used in admin UI.
    /// </summary>
    [JsonPropertyName("checkoutIconHtml")]
    public string? CheckoutIconHtml { get; set; }

    /// <summary>
    /// Custom icon media key (Umbraco media GUID) for checkout display.
    /// If set, this overrides the provider's default icon.
    /// </summary>
    [JsonPropertyName("iconMediaKey")]
    public Guid? IconMediaKey { get; set; }

    /// <summary>
    /// Resolved URL for the custom icon media.
    /// Populated by the API layer when IconMediaKey is set.
    /// </summary>
    [JsonPropertyName("iconMediaUrl")]
    public string? IconMediaUrl { get; set; }

    /// <summary>
    /// Custom styling for the payment method container in checkout.
    /// </summary>
    [JsonPropertyName("checkoutStyle")]
    public PaymentMethodCheckoutStyleDto? CheckoutStyle { get; set; }

    /// <summary>
    /// Description of the payment method.
    /// </summary>
    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>
    /// How this method integrates with the checkout UI.
    /// </summary>
    [JsonPropertyName("integrationType")]
    public PaymentIntegrationType IntegrationType { get; set; }

    /// <summary>
    /// For DirectForm methods, indicates whether checkout must wait for valid contact/address/shipping details
    /// and create/reuse an unpaid invoice before initializing the form session, and re-initialize when totals change.
    /// </summary>
    [JsonPropertyName("requiresInvoiceBeforeSession")]
    public bool RequiresInvoiceBeforeSession { get; set; }

    /// <summary>
    /// Whether this method supports saving payment methods (vaulting) during checkout.
    /// True only when the provider supports vaulting, vaulting is enabled, and the method is HostedFields.
    /// </summary>
    [JsonPropertyName("supportsVaulting")]
    public bool SupportsVaulting { get; set; }

    /// <summary>
    /// Whether this payment method supports recurring subscriptions.
    /// Defaults to <c>true</c> for backward compatibility; single-use methods (e.g., Pay by Bank) return <c>false</c>.
    /// </summary>
    [JsonPropertyName("supportsSubscriptions")]
    public bool SupportsSubscriptions { get; set; } = true;

    /// <summary>
    /// Whether this is an express checkout method (Apple Pay, Google Pay, PayPal).
    /// Express methods appear at the start of checkout and collect customer data from the provider.
    /// </summary>
    [JsonPropertyName("isExpressCheckout")]
    public bool IsExpressCheckout { get; set; }

    /// <summary>
    /// Sort order for display in checkout.
    /// </summary>
    [JsonPropertyName("sortOrder")]
    public int SortOrder { get; set; }

    /// <summary>
    /// Whether this payment method should be shown in customer checkout.
    /// </summary>
    [JsonPropertyName("showInCheckout")]
    public bool ShowInCheckout { get; set; }

    /// <summary>
    /// The type/category of this payment method (e.g., "cards", "apple-pay", "google-pay").
    /// Used for deduplication when multiple providers offer the same method type.
    /// </summary>
    [JsonPropertyName("methodType")]
    public string? MethodType { get; set; }

    /// <summary>
    /// Optional payment method surcharge type (None, FixedAmount, Percentage).
    /// </summary>
    [JsonPropertyName("feeType")]
    public PaymentFeeType FeeType { get; set; } = PaymentFeeType.None;

    /// <summary>
    /// Optional payment method surcharge amount (fixed currency amount or percentage).
    /// </summary>
    [JsonPropertyName("feeAmount")]
    public decimal? FeeAmount { get; set; }

    /// <summary>
    /// Optional tax group applied to the payment fee.
    /// </summary>
    [JsonPropertyName("feeTaxGroupId")]
    public Guid? FeeTaxGroupId { get; set; }

    /// <summary>
    /// Optional SKU assigned to payment fee line items.
    /// </summary>
    [JsonPropertyName("feeSku")]
    public string? FeeSku { get; set; }

    /// <summary>
    /// Estimated payment fee in display currency for the active checkout basket, if applicable.
    /// </summary>
    [JsonPropertyName("displayFeeAmount")]
    public decimal? DisplayFeeAmount { get; set; }

    /// <summary>
    /// Formatted payment fee badge text shown in checkout (e.g., "+£2.50 fee" or "+2.5% fee").
    /// </summary>
    [JsonPropertyName("formattedFeeLabel")]
    public string? FormattedFeeLabel { get; set; }
}
