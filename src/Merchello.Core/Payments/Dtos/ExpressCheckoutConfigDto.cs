namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Configuration for initializing express checkout buttons.
/// </summary>
public class ExpressCheckoutConfigDto
{
    /// <summary>
    /// Currency code for the checkout (e.g., "GBP", "USD").
    /// </summary>
    public required string Currency { get; set; }

    /// <summary>
    /// Total amount for the checkout (including shipping and tax).
    /// </summary>
    public decimal Amount { get; set; }

    /// <summary>
    /// Subtotal amount before shipping and tax.
    /// </summary>
    public decimal SubTotal { get; set; }

    /// <summary>
    /// Shipping amount.
    /// </summary>
    public decimal Shipping { get; set; }

    /// <summary>
    /// Tax amount.
    /// </summary>
    public decimal Tax { get; set; }

    /// <summary>
    /// Number of decimal places for the active currency (e.g., 2 for GBP, 0 for JPY, 3 for BHD).
    /// Used by payment SDKs (Apple Pay, Google Pay) to format amounts correctly.
    /// </summary>
    public int DecimalPlaces { get; set; } = 2;

    /// <summary>
    /// Country code for the store (used for regional features).
    /// </summary>
    public string? CountryCode { get; set; }

    /// <summary>
    /// Whether the basket contains only digital/non-shippable items.
    /// </summary>
    public bool IsDigitalOnly { get; set; }

    /// <summary>
    /// Whether the basket requires shipping address and method selection.
    /// </summary>
    public bool RequiresShipping { get; set; } = true;

    /// <summary>
    /// Express checkout button column layout ("Auto", "SingleColumn", or "TwoColumns").
    /// </summary>
    public string Layout { get; set; } = "Auto";

    /// <summary>
    /// Allowed ISO 3166-1 alpha-2 shipping country codes for native express wallets (Apple Pay, Google Pay, Stripe Express).
    /// Null/empty when no shipping countries are configured or shipping is not required.
    /// </summary>
    public List<string>? AllowedShippingCountries { get; set; }

    /// <summary>
    /// Available express checkout methods with their SDK configuration.
    /// </summary>
    public List<ExpressMethodConfigDto> Methods { get; set; } = [];
}
