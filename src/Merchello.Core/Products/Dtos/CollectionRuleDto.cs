using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Dtos;

/// <summary>
/// API representation of a single automated (Smart) collection rule.
/// </summary>
public class CollectionRuleDto
{
    public CollectionRuleField Field { get; set; }

    public CollectionRuleOperator Operator { get; set; }

    public string Value { get; set; } = string.Empty;
}
