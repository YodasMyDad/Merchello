using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shipping.Models;

namespace Merchello.Core.Localization.Models;

/// <summary>
/// Per-culture localized name for a <see cref="ShippingOption"/> (P4.3).
/// </summary>
public class ShippingOptionTranslation
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public Guid ShippingOptionId { get; set; }

    public string Culture { get; set; } = string.Empty;

    public string? Name { get; set; }

    public DateTime DateUpdatedUtc { get; set; } = DateTime.UtcNow;

    public ShippingOption? ShippingOption { get; set; }
}
