using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Products.Models;

/// <summary>
/// Normalized product tag entity shared across products for fast indexed filtering and autocomplete.
/// </summary>
public class ProductTag
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    /// <summary>
    /// Display name of the tag (e.g., "Summer Sale").
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Normalized lowercase trimmed tag key for case-insensitive uniqueness and lookup.
    /// </summary>
    public string NormalizedName { get; set; } = string.Empty;

    /// <summary>
    /// UTC timestamp when the tag was first created.
    /// </summary>
    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Join records linking this tag to product roots.
    /// </summary>
    public virtual ICollection<ProductRootTag> ProductRootTags { get; set; } = [];
}
