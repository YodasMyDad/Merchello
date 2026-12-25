namespace Merchello.Core.Upsells.Models;

/// <summary>
/// Record stored for upsell impression tracking (used for conversion attribution).
/// </summary>
public class UpsellImpressionRecord
{
    public Guid UpsellRuleId { get; set; }
    public List<Guid> ProductIds { get; set; } = [];
    public UpsellDisplayLocation DisplayLocation { get; set; }
    public DateTime Timestamp { get; set; }

    /// <summary>
    /// The rule put these products in the basket itself, so the shopper did not choose them. Only what is still the
    /// rule's unit when the order is placed counts as sold by the rule.
    /// </summary>
    public bool IsAutoAdded { get; set; }
}
