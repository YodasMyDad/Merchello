using Merchello.Core.Checkout.Models;

namespace Merchello.Core.Checkout.Services.Parameters;

/// <summary>
/// Parameters for thawing frozen basket line item prices.
/// </summary>
public class ThawPricesParameters
{
    public required Basket Basket { get; init; }

    /// <summary>
    /// Freeze window duration in minutes. Items frozen longer than this are thawed.
    /// </summary>
    public int FreezeDurationMinutes { get; init; } = 1440;

    /// <summary>
    /// When true, thaws all frozen line items regardless of expiry timestamp.
    /// </summary>
    public bool Force { get; init; }

    /// <summary>
    /// When true, reloads live catalog product prices from the database for thawed product line items.
    /// </summary>
    public bool RefreshFromCatalog { get; init; } = true;

    /// <summary>
    /// Optional reference UTC time (defaults to DateTime.UtcNow).
    /// </summary>
    public DateTime? UtcNow { get; init; }
}
