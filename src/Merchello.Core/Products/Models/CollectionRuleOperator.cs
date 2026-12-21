using System.Text.Json.Serialization;

namespace Merchello.Core.Products.Models;

/// <summary>
/// Comparison operator for a <see cref="CollectionRule"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CollectionRuleOperator
{
    Equals = 0,
    NotEquals = 10,
    GreaterThan = 20,
    LessThan = 30,
    Contains = 40,
    StartsWith = 50
}
