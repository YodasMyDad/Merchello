namespace Merchello.Core.Products.Models;

/// <summary>
/// A single evaluation condition for an automated (Smart) <see cref="ProductCollection"/>.
/// </summary>
public class CollectionRule
{
    public CollectionRuleField Field { get; set; }

    public CollectionRuleOperator Operator { get; set; }

    public string Value { get; set; } = string.Empty;
}
