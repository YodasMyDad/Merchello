namespace Merchello.Core.Products.Models;

/// <summary>
/// Publishing lifecycle status of a product root (P5.3).
/// Defaults to <see cref="Active"/> (10) so all upgraded existing products remain live.
/// </summary>
public enum ProductStatus
{
    Draft = 0,
    Active = 10,
    Archived = 20
}
