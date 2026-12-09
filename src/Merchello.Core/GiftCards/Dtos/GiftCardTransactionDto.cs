using Merchello.Core.GiftCards.Models;

namespace Merchello.Core.GiftCards.Dtos;

public class GiftCardTransactionDto
{
    public Guid Id { get; set; }
    public Guid GiftCardId { get; set; }
    public GiftCardTransactionType TransactionType { get; set; }
    public string TransactionTypeLabel { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public decimal BalanceAfter { get; set; }
    public Guid? InvoiceId { get; set; }
    public Guid? PaymentId { get; set; }
    public Guid? ReturnId { get; set; }
    public string? Description { get; set; }
    public string? TransactionReference { get; set; }
    public string? PerformedBy { get; set; }
    public DateTime DateCreated { get; set; }
}
