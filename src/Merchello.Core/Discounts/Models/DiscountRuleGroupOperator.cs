using System.Text.Json.Serialization;

namespace Merchello.Core.Discounts.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DiscountRuleGroupOperator
{
    All = 0,
    Any = 1,
    Funnel = 2
}
