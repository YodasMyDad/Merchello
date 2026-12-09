using Merchello.Automate.Triggers.Base;
namespace Merchello.Automate.Triggers.Discounts;

public sealed class DiscountCodeAppliedTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid BasketId { get; init; }
    public Guid DiscountId { get; init; }
    public string DiscountName { get; init; } = string.Empty;
    public string? DiscountCode { get; init; }
    public string ValueType { get; init; } = string.Empty;
    public decimal Value { get; init; }
    public Guid? CustomerId { get; init; }
    public decimal BasketTotal { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public DateTime AppliedAtUtc { get; init; }
}
