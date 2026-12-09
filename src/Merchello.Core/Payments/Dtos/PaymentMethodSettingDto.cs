using Merchello.Core.Payments.Models;

namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// DTO for payment method settings returned from API.
/// Combines the method definition with its persisted settings.
/// </summary>
public class PaymentMethodSettingDto
{
    /// <summary>
    /// Method alias (e.g., "cards", "applepay", "paypal").
    /// </summary>
    public required string MethodAlias { get; set; }

    /// <summary>
    /// Display name (from setting override or method definition).
    /// </summary>
    public required string DisplayName { get; set; }

    /// <summary>
    /// Original display name from the provider definition.
    /// </summary>
    public string? DefaultDisplayName { get; set; }

    /// <summary>
    /// Custom display name override. Null if using provider default.
    /// </summary>
    public string? DisplayNameOverride { get; set; }

    /// <summary>
    /// Icon identifier.
    /// </summary>
    public string? Icon { get; set; }

    /// <summary>
    /// Icon HTML/SVG markup for the payment method.
    /// </summary>
    public string? IconHtml { get; set; }

    /// <summary>
    /// Custom icon media key (Umbraco media). Null if using provider default.
    /// </summary>
    public Guid? IconMediaKey { get; set; }

    /// <summary>
    /// Resolved URL for custom icon media. Null if no custom icon or media not found.
    /// </summary>
    public string? IconMediaUrl { get; set; }

    /// <summary>
    /// Custom checkout style override. Null if using provider default.
    /// </summary>
    public PaymentMethodCheckoutStyleDto? CheckoutStyleOverride { get; set; }

    /// <summary>
    /// Method description.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Whether the method is enabled.
    /// </summary>
    public bool IsEnabled { get; set; }

    /// <summary>
    /// Sort order for display.
    /// </summary>
    public int SortOrder { get; set; }

    /// <summary>
    /// Whether this is an express checkout method.
    /// </summary>
    public bool IsExpressCheckout { get; set; }

    /// <summary>
    /// Method type for deduplication. Use values from <see cref="Models.PaymentMethodTypes"/>.
    /// </summary>
    public string? MethodType { get; set; }

    /// <summary>
    /// Optional payment method surcharge type (None, FixedAmount, Percentage).
    /// </summary>
    public PaymentFeeType FeeType { get; set; } = PaymentFeeType.None;

    /// <summary>
    /// Optional payment method surcharge amount (currency or percentage depending on FeeType).
    /// </summary>
    public decimal? FeeAmount { get; set; }

    /// <summary>
    /// Optional tax group applied to the payment method fee.
    /// </summary>
    public Guid? FeeTaxGroupId { get; set; }

    /// <summary>
    /// Optional SKU assigned to payment fee line items.
    /// </summary>
    public string? FeeSku { get; set; }

    /// <summary>
    /// Regions/countries where this payment method is available.
    /// Empty/null means globally available.
    /// </summary>
    public IReadOnlyList<PaymentMethodRegionDto>? SupportedRegions { get; set; }
}
