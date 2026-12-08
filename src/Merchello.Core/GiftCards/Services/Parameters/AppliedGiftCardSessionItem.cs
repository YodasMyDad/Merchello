namespace Merchello.Core.GiftCards.Services.Parameters;

/// <summary>
/// Stored in CheckoutSession to track each gift card applied during split-tender checkout.
/// </summary>
public class AppliedGiftCardSessionItem
{
    public Guid GiftCardId { get; set; }
    public string Code { get; set; } = string.Empty;
    public string? Pin { get; set; }
    public string MaskedCode { get; set; } = string.Empty;
    public string CurrencyCode { get; set; } = "USD";
    public decimal AppliedAmount { get; set; }
    public decimal AvailableBalance { get; set; }
}
