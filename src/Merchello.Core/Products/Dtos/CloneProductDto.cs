using System.ComponentModel.DataAnnotations;

namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Options for cloning a product root and its variants into a new Draft product.
/// </summary>
public class CloneProductDto
{
    [MaxLength(500)]
    public string? NewRootName { get; set; }

    [MaxLength(50)]
    public string? SkuSuffix { get; set; }

    /// <summary>
    /// When true (default), warehouse stock quantities on the cloned variants are initialized to 0.
    /// </summary>
    public bool ZeroStock { get; set; } = true;

    public bool CopyMedia { get; set; } = true;

    public bool CopyCollections { get; set; } = true;

    public bool CopyTags { get; set; } = true;

    public bool CopyFilters { get; set; } = true;

    public bool CopyPackages { get; set; } = true;
}
