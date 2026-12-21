using System.Text.Json.Serialization;

namespace Merchello.Core.Products.Models;

/// <summary>
/// Default product merchandising sort order for a <see cref="ProductCollection"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CollectionSortOrder
{
    /// <summary>
    /// Manual merchandising order using <see cref="ProductRootCollection.SortOrder"/> (ties broken by title A-Z).
    /// </summary>
    Featured = 0,

    /// <summary>
    /// Highest sales volume first (completed orders).
    /// </summary>
    BestSelling = 10,

    /// <summary>
    /// Alphabetical title A to Z.
    /// </summary>
    TitleAsc = 20,

    /// <summary>
    /// Alphabetical title Z to A.
    /// </summary>
    TitleDesc = 30,

    /// <summary>
    /// Lowest price first.
    /// </summary>
    PriceAsc = 40,

    /// <summary>
    /// Highest price first.
    /// </summary>
    PriceDesc = 50,

    /// <summary>
    /// Most recently created products first.
    /// </summary>
    Newest = 60,

    /// <summary>
    /// Oldest created products first.
    /// </summary>
    Oldest = 70
}
