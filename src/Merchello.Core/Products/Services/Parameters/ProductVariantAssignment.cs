namespace Merchello.Core.Products.Services.Parameters;

/// <summary>
/// One combination of option values, and the existing variant that goes on as it.
/// </summary>
public class ProductVariantAssignment
{
    /// <summary>
    /// One value name for each variant option in <see cref="SaveProductOptionsParameters.Options"/>, in that order.
    /// </summary>
    public required IReadOnlyList<string> ValueNames { get; init; }

    /// <summary>
    /// The existing variant that goes on as this combination, or null when it must be a new variant.
    /// </summary>
    public Guid? VariantId { get; init; }
}
