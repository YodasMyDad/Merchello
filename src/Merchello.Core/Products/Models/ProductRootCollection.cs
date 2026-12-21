namespace Merchello.Core.Products.Models;

/// <summary>
/// Explicit join entity for <c>merchelloProductRootCollections</c>, storing manual
/// merchandising sort order and whether the membership is managed automatically by Smart Collection rules.
/// </summary>
public class ProductRootCollection
{
    public Guid CollectionId { get; set; }

    public virtual ProductCollection Collection { get; set; } = null!;

    public Guid ProductRootId { get; set; }

    public virtual ProductRoot ProductRoot { get; set; } = null!;

    /// <summary>
    /// Merchandising position used by <see cref="CollectionSortOrder.Featured"/> (lower first).
    /// </summary>
    public int SortOrder { get; set; }

    /// <summary>
    /// True when this row was materialized automatically by an <see cref="CollectionType.Automated"/> collection.
    /// </summary>
    public bool IsAutomatic { get; set; }
}
