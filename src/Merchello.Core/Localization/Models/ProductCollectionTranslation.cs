using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Localization.Models;

/// <summary>
/// Per-culture localized name for a <see cref="ProductCollection"/> (P4.3).
/// </summary>
public class ProductCollectionTranslation
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public Guid ProductCollectionId { get; set; }

    public string Culture { get; set; } = string.Empty;

    public string? Name { get; set; }

    public DateTime DateUpdatedUtc { get; set; } = DateTime.UtcNow;

    public ProductCollection? ProductCollection { get; set; }
}
