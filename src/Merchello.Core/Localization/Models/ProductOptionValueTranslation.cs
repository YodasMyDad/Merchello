using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Localization.Models;

/// <summary>
/// Per-culture localized display name for a <see cref="ProductOptionValue"/> stored in JSON on <see cref="ProductRoot"/> (P4.3).
/// </summary>
public class ProductOptionValueTranslation
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public Guid ProductRootId { get; set; }

    public Guid ProductOptionValueId { get; set; }

    public string Culture { get; set; } = string.Empty;

    public string? Name { get; set; }

    public string? FullName { get; set; }

    public DateTime DateUpdatedUtc { get; set; } = DateTime.UtcNow;

    public ProductRoot? ProductRoot { get; set; }
}
