using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Services;

/// <summary>
/// One combination of option values that a product must have after its options were changed.
/// </summary>
/// <param name="Values">The option values, in option order.</param>
/// <param name="Existing">The variant that goes on as this combination, or null when a new variant is needed.</param>
/// <param name="Template">The variant that a new variant takes its price and settings from.</param>
internal sealed record VariantCombination(List<ProductOptionValue> Values, Product? Existing, Product? Template);
