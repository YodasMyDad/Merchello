using Merchello.Automate.Triggers.Base;
namespace Merchello.Automate.Triggers.GiftCards;

public sealed class GiftCardRedeemedTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid GiftCardId { get; init; }
    public Guid TransactionId { get; init; }
    public string MaskedCode { get; init; } = string.Empty;
    public decimal AmountRedeemed { get; init; }
    public decimal BalanceAfter { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public Guid? InvoiceId { get; init; }
    public Guid? IssuedToCustomerId { get; init; }
    public DateTime DateCreatedUtc { get; init; }
}
