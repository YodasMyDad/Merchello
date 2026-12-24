namespace Merchello.Core.GiftCards.Services.Parameters;

public class RefundToGiftCardParameters
{
    public Guid GiftCardId { get; set; }
    public decimal Amount { get; set; }
    public Guid? InvoiceId { get; set; }
    public Guid? PaymentId { get; set; }
    public Guid? ReturnId { get; set; }
    public string? Description { get; set; }
    public string? TransactionReference { get; set; }
    public string? PerformedBy { get; set; }

    /// <summary>
    /// Puts back a redemption that did not become a payment. It then also goes to a suspended card, which stays suspended.
    /// When the card cannot take it, for example because it is cancelled, staff read on the invoice what to do.
    /// </summary>
    internal bool IsReversal { get; init; }
}
