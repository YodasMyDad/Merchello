using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Localization.Models;

/// <summary>
/// Per-culture localized copy, URL slug, SEO metadata, and element property JSON for a <see cref="ProductRoot"/> (P4.3).
/// </summary>
public class ProductRootTranslation
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public Guid ProductRootId { get; set; }

    public string Culture { get; set; } = string.Empty;

    public string? RootName { get; set; }

    public string? RootUrl { get; set; }

    public string? PageTitle { get; set; }

    public string? MetaDescription { get; set; }

    public string? Description { get; set; }

    public string? ElementPropertyDataJson { get; set; }

    public DateTime DateUpdatedUtc { get; set; } = DateTime.UtcNow;

    public ProductRoot? ProductRoot { get; set; }
}
