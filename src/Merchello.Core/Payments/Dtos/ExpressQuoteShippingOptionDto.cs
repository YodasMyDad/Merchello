namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Shipping option returned for an express wallet quote in presentment currency.
/// </summary>
public class ExpressQuoteShippingOptionDto
{
    /// <summary>
    /// Stable shipping group ID.
    /// </summary>
    public Guid GroupId { get; set; }

    /// <summary>
    /// Shipping group name (e.g., "Shipment from Main Warehouse").
    /// </summary>
    public string GroupName { get; set; } = string.Empty;

    /// <summary>
    /// Unified selection key ("so:{guid}" or "dyn:{provider}:{serviceCode}").
    /// </summary>
    public string SelectionKey { get; set; } = string.Empty;

    /// <summary>
    /// Display name of the shipping method.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Optional delivery timeframe description (e.g., "2-3 days").
    /// </summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// Shipping cost in presentment currency.
    /// </summary>
    public decimal Amount { get; set; }

    /// <summary>
    /// Shipping cost in minor currency units (e.g. cents/pence) for wallet SDKs.
    /// </summary>
    public long AmountMinorUnits { get; set; }

    /// <summary>
    /// Formatted shipping cost string in presentment currency.
    /// </summary>
    public string FormattedAmount { get; set; } = string.Empty;

    /// <summary>
    /// Whether this option is currently selected for its group.
    /// </summary>
    public bool IsSelected { get; set; }
}
