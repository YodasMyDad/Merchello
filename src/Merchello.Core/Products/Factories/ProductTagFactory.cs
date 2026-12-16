using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Products.Factories;

public class ProductTagFactory
{
    public const int MaxTagLength = 100;

    public static string NormalizeTagName(string rawName)
    {
        var trimmed = (rawName ?? string.Empty).Trim();
        if (trimmed.Length > MaxTagLength)
        {
            trimmed = trimmed[..MaxTagLength].Trim();
        }

        return trimmed.ToLowerInvariant();
    }

    public ProductTag Create(string name)
    {
        var displayName = (name ?? string.Empty).Trim();
        if (displayName.Length > MaxTagLength)
        {
            displayName = displayName[..MaxTagLength].Trim();
        }

        return new ProductTag
        {
            Id = GuidExtensions.NewSequentialGuid,
            Name = displayName,
            NormalizedName = displayName.ToLowerInvariant(),
            DateCreatedUtc = DateTime.UtcNow
        };
    }

    public ProductRootTag CreateLink(Guid productRootId, Guid productTagId)
    {
        return new ProductRootTag
        {
            ProductRootId = productRootId,
            ProductTagId = productTagId
        };
    }
}
