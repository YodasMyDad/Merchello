namespace Merchello.Core.GiftCards.Services.Parameters;

public class RedeemGiftCardParameters
{
    public required string Code { get; set; }
    public string? Pin { get; set; }

    /// <summary>
    /// Skips PIN verification for a card whose PIN the shopper already proved earlier in the same checkout.
    /// Never set this from request input.
    /// </summary>
    public bool IsPinPreVerified { get; set; }

    public decimal Amount { get; set; }
    public string? CurrencyCode { get; set; }
    public Guid? InvoiceId { get; set; }
    public Guid? PaymentId { get; set; }
    public string? TransactionReference { get; set; }
    public string? Description { get; set; }
    public string? PerformedBy { get; set; }
}
