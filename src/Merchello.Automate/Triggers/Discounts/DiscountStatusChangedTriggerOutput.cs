using Merchello.Automate.Triggers.Base;
namespace Merchello.Automate.Triggers.Discounts;

public sealed class DiscountStatusChangedTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid DiscountId { get; init; }
    public string DiscountName { get; init; } = string.Empty;
    public string? DiscountCode { get; init; }
    public string OldStatus { get; init; } = string.Empty;
    public string NewStatus { get; init; } = string.Empty;
    public DateTime StartsAtUtc { get; init; }
    public DateTime? EndsAtUtc { get; init; }
    public DateTime ChangedAtUtc { get; init; }
}
