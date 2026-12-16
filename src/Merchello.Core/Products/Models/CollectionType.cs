using System.Text.Json.Serialization;

namespace Merchello.Core.Products.Models;

/// <summary>
/// Controls whether collection membership is curated manually or maintained automatically by rules.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CollectionType
{
    /// <summary>
    /// Products are explicitly added, removed, and ordered by merchants.
    /// </summary>
    Manual = 0,

    /// <summary>
    /// Products are materialized automatically from <see cref="ProductCollection.Rules"/>.
    /// </summary>
    Automated = 10
}
