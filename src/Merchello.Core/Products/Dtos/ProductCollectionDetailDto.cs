using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Full merchandising, SEO, sorting, and rule configuration for a product collection.
/// </summary>
public class ProductCollectionDetailDto
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Slug { get; set; }

    public string? Description { get; set; }

    public Guid? ImageMediaKey { get; set; }

    public string? ImageUrl { get; set; }

    public string? PageTitle { get; set; }

    public string? MetaDescription { get; set; }

    public bool NoIndex { get; set; }

    public CollectionSortOrder DefaultSortOrder { get; set; } = CollectionSortOrder.Featured;

    public CollectionType CollectionType { get; set; } = CollectionType.Manual;

    public CollectionRuleMatchMode RuleMatchMode { get; set; } = CollectionRuleMatchMode.All;

    public List<CollectionRuleDto> Rules { get; set; } = [];

    public int ProductCount { get; set; }

    public DateTime? LastEvaluatedAtUtc { get; set; }

    public DateTime? DateCreatedUtc { get; set; }

    public DateTime? DateUpdatedUtc { get; set; }
}
