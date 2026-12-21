using System.Text.Json.Serialization;

namespace Merchello.Core.Discounts.Models;

/// <summary>
/// Controls how Merchello resolves conflicts between non-combinable discounts on a basket.
/// Priority (0) preserves the legacy priority-ordered greedy behavior.
/// BestDiscountWins (10) evaluates valid combinable subsets and picks the combination yielding the largest total savings.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DiscountSelectionMode
{
    /// <summary>
    /// Selects discounts greedily by ascending Priority (lower number wins). Default for backward compatibility.
    /// </summary>
    Priority = 0,

    /// <summary>
    /// Evaluates valid combinable subsets and selects the combination that saves the customer the most money.
    /// </summary>
    BestDiscountWins = 10
}
