namespace Merchello.Core.Discounts.Models;

/// <summary>
/// Serializable composable rule node supporting nested Match ALL, Match ANY, and sequential FUNNEL item filtering.
/// </summary>
public class DiscountRuleNode
{
    /// <summary>
    /// "Group" (evaluates Children using Operator) or "Rule" (evaluates RuleAlias via IDiscountRuleProvider).
    /// </summary>
    public string NodeType { get; set; } = "Group";

    /// <summary>
    /// Logical operator for group nodes: All, Any, or Funnel (sequentially filters matching line items).
    /// </summary>
    public DiscountRuleGroupOperator Operator { get; set; } = DiscountRuleGroupOperator.All;

    /// <summary>
    /// Alias of the IDiscountRuleProvider when NodeType == "Rule" (e.g., "payment-method", "shipping-method", "country").
    /// </summary>
    public string? RuleAlias { get; set; }

    /// <summary>
    /// Optional settings passed to the rule provider.
    /// </summary>
    public Dictionary<string, string> Settings { get; set; } = [];

    /// <summary>
    /// When true, negates the evaluation result of this node.
    /// </summary>
    public bool Negate { get; set; }

    /// <summary>
    /// Child nodes for Group nodes.
    /// </summary>
    public List<DiscountRuleNode> Children { get; set; } = [];
}
