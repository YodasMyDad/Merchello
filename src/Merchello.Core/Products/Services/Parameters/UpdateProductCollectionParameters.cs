using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Services.Parameters;

/// <summary>
/// RORO parameter model for updating a rich or automated (Smart) product collection.
/// Nullable optional fields preserve existing values unless explicitly provided.
/// </summary>
public class UpdateProductCollectionParameters
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public string? Slug { get; init; }

    public string? Description { get; init; }

    public Guid? ImageMediaKey { get; init; }

    public bool ClearImage { get; init; }

    public string? PageTitle { get; init; }

    public string? MetaDescription { get; init; }

    public bool? NoIndex { get; init; }

    public CollectionSortOrder? DefaultSortOrder { get; init; }

    public CollectionType? CollectionType { get; init; }

    public CollectionRuleMatchMode? RuleMatchMode { get; init; }

    public List<CollectionRule>? Rules { get; init; }
}
