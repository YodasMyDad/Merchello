using Merchello.Core.GiftCards.Dtos;

namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Unified checkout response returned when applying a discount code or gift card from the unified promo input.
/// </summary>
public class ApplyPromoCodeResponseDto
{
    public bool Success { get; set; }

    /// <summary>
    /// Indicates which promo mechanism succeeded: "discount" or "gift_card" (null on failure).
    /// </summary>
    public string? AppliedType { get; set; }

    public string? Message { get; set; }

    /// <summary>
    /// Populated when a promotional discount code was applied.
    /// </summary>
    public CheckoutBasketDto? Basket { get; set; }

    /// <summary>
    /// Display-currency discount change for analytics when a discount code was applied.
    /// </summary>
    public decimal DiscountDelta { get; set; }

    /// <summary>
    /// Non-blocking discount warnings (e.g. combination rules).
    /// </summary>
    public List<string> Warnings { get; set; } = [];

    /// <summary>
    /// Populated when a gift card was applied.
    /// </summary>
    public GiftCardCheckoutResultDto? GiftCardResult { get; set; }
}
