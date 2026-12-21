namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Normalized product tag summary for Backoffice autocomplete and filtering.
/// </summary>
public class ProductTagDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string NormalizedName { get; set; } = string.Empty;
    public int ProductCount { get; set; }
}
