using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Product collection data transfer object for list display
/// </summary>
public class ProductCollectionDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Slug { get; set; }
    public string? Description { get; set; }
    public Guid? ImageMediaKey { get; set; }
    public string? ImageUrl { get; set; }
    public CollectionSortOrder DefaultSortOrder { get; set; } = CollectionSortOrder.Featured;
    public CollectionType CollectionType { get; set; } = CollectionType.Manual;
    public CollectionRuleMatchMode RuleMatchMode { get; set; } = CollectionRuleMatchMode.All;
    public int RuleCount { get; set; }
    public DateTime? LastEvaluatedAtUtc { get; set; }
    public int ProductCount { get; set; }
}
