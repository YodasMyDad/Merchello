namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Non-mutating live quote response for express checkout wallets in presentment currency.
/// </summary>
public class ExpressQuoteResponseDto
{
    /// <summary>
    /// Whether the destination is shippable and totals were calculated.
    /// </summary>
    public bool Success { get; set; }

    /// <summary>
    /// Whether all items in the basket can ship to the requested destination.
    /// </summary>
    public bool IsShippable { get; set; }

    /// <summary>
    /// Error message if unshippable or validation failed.
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// Machine-readable error code (e.g. "INVALID_SHIPPING_ADDRESS", "STOCK_UNAVAILABLE").
    /// </summary>
    public string? ErrorCode { get; set; }

    /// <summary>
    /// ISO 4217 presentment currency code.
    /// </summary>
    public string CurrencyCode { get; set; } = string.Empty;

    /// <summary>
    /// Decimal places for the presentment currency.
    /// </summary>
    public int DecimalPlaces { get; set; } = 2;

    /// <summary>
    /// Subtotal in presentment currency.
    /// </summary>
    public decimal SubTotal { get; set; }

    /// <summary>
    /// Discount total in presentment currency.
    /// </summary>
    public decimal Discount { get; set; }

    /// <summary>
    /// Tax total in presentment currency.
    /// </summary>
    public decimal Tax { get; set; }

    /// <summary>
    /// Shipping total in presentment currency.
    /// </summary>
    public decimal Shipping { get; set; }

    /// <summary>
    /// Grand total in presentment currency.
    /// </summary>
    public decimal Total { get; set; }

    /// <summary>
    /// Grand total in minor currency units (e.g. cents/pence) for Stripe/Apple Pay/Google Pay.
    /// </summary>
    public long TotalMinorUnits { get; set; }

    /// <summary>
    /// Selected shipping option key for single-group baskets (null for digital-only or multi-group).
    /// </summary>
    public string? SelectedSelectionKey { get; set; }

    /// <summary>
    /// Effective shipping selections keyed by GroupId.
    /// </summary>
    public Dictionary<Guid, string> SelectedShippingOptions { get; set; } = [];

    /// <summary>
    /// Available shipping options in presentment currency.
    /// </summary>
    public List<ExpressQuoteShippingOptionDto> ShippingOptions { get; set; } = [];
}
