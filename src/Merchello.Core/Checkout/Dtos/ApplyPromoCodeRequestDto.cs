namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Unified checkout request for applying either a promotional discount code or a gift card code (with optional PIN).
/// </summary>
public class ApplyPromoCodeRequestDto
{
    /// <summary>
    /// Discount code or gift card code entered by the shopper.
    /// </summary>
    public required string Code { get; set; }

    /// <summary>
    /// Optional gift card PIN (only used when applying a PIN-protected gift card).
    /// </summary>
    public string? Pin { get; set; }
}
