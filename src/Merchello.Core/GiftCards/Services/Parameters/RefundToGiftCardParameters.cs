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
}
