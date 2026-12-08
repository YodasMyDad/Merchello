using Merchello.Automate.Triggers.Base;
namespace Merchello.Automate.Triggers.Checkout;

public sealed class CheckoutAbandonedTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid AbandonedCheckoutId { get; init; }
    public Guid? BasketId { get; init; }
    public string Stage { get; init; } = string.Empty;
    public int EmailSequenceNumber { get; init; }
    public string? CustomerEmail { get; init; }
    public string? CustomerName { get; init; }
    public decimal BasketTotal { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public decimal BasketTotalInStoreCurrency { get; init; }
    public string StoreCurrencyCode { get; init; } = string.Empty;
    public string FormattedTotal { get; init; } = string.Empty;
    public int ItemCount { get; init; }
    public string? RecoveryLink { get; init; }
}
