namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Request payload for excluding or allowing single shipping options. Options that are not named keep their setting.
/// </summary>
public class ChangeShippingExclusionsDto
{
    /// <summary>
    /// Limits the change to one variant. Leave out to change every variant of the product.
    /// </summary>
    public Guid? VariantId { get; set; }

    public List<Guid> ExcludeShippingOptionIds { get; set; } = [];

    public List<Guid> AllowShippingOptionIds { get; set; } = [];
}
