namespace Merchello.Core.Products.Services.Parameters;

/// <summary>
/// Parameters for excluding or allowing single shipping options.
/// </summary>
public class ChangeShippingExclusionsParameters
{
    public required Guid ProductRootId { get; init; }

    /// <summary>
    /// Limits the change to one variant. Null changes every variant of the product.
    /// </summary>
    public Guid? VariantId { get; init; }

    public IReadOnlyCollection<Guid> ExcludeShippingOptionIds { get; init; } = [];

    public IReadOnlyCollection<Guid> AllowShippingOptionIds { get; init; } = [];
}
