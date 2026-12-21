using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Public, cycle-free representation of a Merchello product collection for Umbraco Content Delivery API responses.
/// </summary>
public class DeliveryApiCollectionDto
{
    public Guid Id { get; init; }

    public string? Name { get; init; }

    public string? Slug { get; init; }

    public string? Description { get; init; }

    public Guid? ImageMediaKey { get; init; }

    public string? ImageUrl { get; init; }

    public string? PageTitle { get; init; }

    public string? MetaDescription { get; init; }

    public bool NoIndex { get; init; }

    public CollectionSortOrder DefaultSortOrder { get; init; }

    public CollectionType CollectionType { get; init; }
}
