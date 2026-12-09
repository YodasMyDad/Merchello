using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Localization.Models;

/// <summary>
/// Per-culture localized name for a <see cref="ProductFilter"/> (P4.3).
/// </summary>
public class ProductFilterTranslation
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public Guid ProductFilterId { get; set; }

    public string Culture { get; set; } = string.Empty;

    public string? Name { get; set; }

    public DateTime DateUpdatedUtc { get; set; } = DateTime.UtcNow;

    public ProductFilter? ProductFilter { get; set; }
}
