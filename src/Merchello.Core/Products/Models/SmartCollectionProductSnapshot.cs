namespace Merchello.Core.Products.Models;

/// <summary>
/// Lightweight product root projection used for SQLite-safe in-memory smart collection rule evaluation.
/// </summary>
public class SmartCollectionProductSnapshot
{
    public Guid ProductRootId { get; init; }

    public string? RootName { get; init; }

    public string? RootUrl { get; init; }

    public string? Vendor { get; init; }

    public ProductStatus Status { get; init; } = ProductStatus.Active;

    public bool IsDigitalProduct { get; init; }

    public Guid ProductTypeId { get; init; }

    public string? ProductTypeName { get; init; }

    public string? ProductTypeAlias { get; init; }

    public string? PrimaryRootImage { get; init; }

    public List<string> Tags { get; init; } = [];

    public List<SmartCollectionVariantSnapshot> Variants { get; init; } = [];

    /// <summary>
    /// Computed effective in-stock state (populated including explode-component bundle checks when applicable).
    /// </summary>
    public bool IsInStock { get; set; }
}
