using Merchello.Automate.Triggers.Base;
namespace Merchello.Automate.Triggers.Checkout;

public sealed class CheckoutRecoveredTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid AbandonedCheckoutId { get; init; }
    public Guid? BasketId { get; init; }
    public string? CustomerEmail { get; init; }
    public decimal BasketTotal { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public DateTime OriginalAbandonmentDateUtc { get; init; }
    public DateTime RecoveredDateUtc { get; init; }
    public double HoursToRecovery { get; init; }
}
