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
    /// <summary>
    /// Optional explicit cap requested by the customer when applying the gift card.
    /// Null means the customer applied the full available balance (scales up if basket total grows).
    /// </summary>
    public decimal? MaxApplyAmount { get; set; }
}
