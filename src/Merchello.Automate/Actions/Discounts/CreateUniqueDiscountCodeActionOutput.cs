namespace Merchello.Automate.Actions.Discounts;

public sealed class CreateUniqueDiscountCodeActionOutput
{
    public Guid DiscountId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Code { get; init; } = string.Empty;
    public string ValueType { get; init; } = string.Empty;
    public decimal Value { get; init; }
    public DateTime StartsAtUtc { get; init; }
    public DateTime? EndsAtUtc { get; init; }
}
