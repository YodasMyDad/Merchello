using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Dtos;

/// <summary>
/// DTO for creating a new product collection
/// </summary>
public class CreateProductCollectionDto
{
    public required string Name { get; set; }
    public string? Slug { get; set; }
    public string? Description { get; set; }
    public Guid? ImageMediaKey { get; set; }
    public string? PageTitle { get; set; }
    public string? MetaDescription { get; set; }
    public bool NoIndex { get; set; }
    public CollectionSortOrder? DefaultSortOrder { get; set; }
    public CollectionType? CollectionType { get; set; }
    public CollectionRuleMatchMode? RuleMatchMode { get; set; }
    public List<CollectionRuleDto>? Rules { get; set; }
}
