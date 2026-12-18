namespace Merchello.Core.Search.Models;

/// <summary>
/// Single ranked product hit returned by <see cref="Providers.Interfaces.ISearchProvider"/> (P5.4).
/// </summary>
public class SearchHit
{
    public Guid ProductRootId { get; set; }
    public Guid? DefaultProductId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Sku { get; set; }
    public string? RootUrl { get; set; }
    public string? ImageUrl { get; set; }
    public decimal MinPrice { get; set; }
    public decimal MaxPrice { get; set; }
    public bool InStock { get; set; }
    public double Score { get; set; }
    public string? ProductTypeName { get; set; }
    public List<string> CollectionNames { get; set; } = [];
    public double? AverageRating { get; set; }
    public int ReviewCount { get; set; }
}
