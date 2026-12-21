using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Services.Parameters;

/// <summary>
/// RORO parameter model for creating a rich or automated (Smart) product collection.
/// </summary>
public class CreateProductCollectionParameters
{
    public required string Name { get; init; }

    public Guid? Id { get; init; }

    public string? Slug { get; init; }

    public string? Description { get; init; }

    public Guid? ImageMediaKey { get; init; }

    public string? PageTitle { get; init; }

    public string? MetaDescription { get; init; }

    public bool NoIndex { get; init; }

    public CollectionSortOrder DefaultSortOrder { get; init; } = CollectionSortOrder.Featured;

    public CollectionType CollectionType { get; init; } = CollectionType.Manual;

    public CollectionRuleMatchMode RuleMatchMode { get; init; } = CollectionRuleMatchMode.All;

    public List<CollectionRule>? Rules { get; init; }
}
