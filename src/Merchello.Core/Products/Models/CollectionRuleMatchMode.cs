using System.Text.Json.Serialization;

namespace Merchello.Core.Products.Models;

/// <summary>
/// Determines how multiple rules on an automated collection are combined.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CollectionRuleMatchMode
{
    /// <summary>
    /// All rules must match (logical AND).
    /// </summary>
    All = 0,

    /// <summary>
    /// At least one rule must match (logical OR).
    /// </summary>
    Any = 10
}
