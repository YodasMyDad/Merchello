using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Services.Parameters;

/// <summary>
/// RORO query parameters for paging and sorting products inside a Backoffice collection workspace.
/// </summary>
public class CollectionProductsQueryParameters
{
    public required Guid CollectionId { get; init; }

    public int Page { get; init; } = 1;

    public int PageSize { get; init; } = 50;

    public string? Search { get; init; }

    /// <summary>
    /// Optional explicit sort override. When null, uses the collection's <see cref="ProductCollection.DefaultSortOrder"/>.
    /// </summary>
    public CollectionSortOrder? SortOrder { get; init; }
}
