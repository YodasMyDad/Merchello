using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Dtos;

/// <summary>
/// DTO for updating an existing product collection.
/// Optional fields left null preserve existing persisted values for backward-compatible callers.
/// </summary>
public class UpdateProductCollectionDto
{
    public required string Name { get; set; }
    public string? Slug { get; set; }
    public string? Description { get; set; }
    public Guid? ImageMediaKey { get; set; }
    public bool? ClearImage { get; set; }
    public string? PageTitle { get; set; }
    public string? MetaDescription { get; set; }
    public bool? NoIndex { get; set; }
    public CollectionSortOrder? DefaultSortOrder { get; set; }
    public CollectionType? CollectionType { get; set; }
    public CollectionRuleMatchMode? RuleMatchMode { get; set; }
    public List<CollectionRuleDto>? Rules { get; set; }
}
