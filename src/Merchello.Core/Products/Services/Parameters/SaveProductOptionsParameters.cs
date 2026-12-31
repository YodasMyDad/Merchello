using Merchello.Core.Products.Dtos;

namespace Merchello.Core.Products.Services.Parameters;

public class SaveProductOptionsParameters
{
    public required Guid ProductRootId { get; init; }

    /// <summary>
    /// Every option of the product. An option that is not listed is deleted.
    /// </summary>
    public required List<SaveProductOptionDto> Options { get; init; }

    /// <summary>
    /// For a caller that knows which variant belongs to which combination when an option is added or removed. The other
    /// variants and combinations are matched by the usual rule.
    /// </summary>
    public IReadOnlyList<ProductVariantAssignment> VariantAssignments { get; init; } = [];

    /// <summary>
    /// The variants that may be deleted when an option is added or removed. When the save would delete another one,
    /// nothing is saved. Null means any variant.
    /// </summary>
    public IReadOnlyCollection<Guid>? RemovableVariantIds { get; init; }
}
