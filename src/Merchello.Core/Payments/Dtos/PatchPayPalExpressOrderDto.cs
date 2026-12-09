namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Request DTO for patching an in-progress PayPal Express order server-side
/// after a shipping address or shipping option change in the PayPal checkout sheet.
/// Totals are always recalculated server-side from the active basket.
/// </summary>
public class PatchPayPalExpressOrderDto
{
    /// <summary>
    /// The PayPal Order ID to patch.
    /// </summary>
    public string OrderId { get; set; } = string.Empty;

    /// <summary>
    /// ISO 3166-1 alpha-2 country code (e.g., "US", "GB").
    /// </summary>
    public string CountryCode { get; set; } = string.Empty;

    /// <summary>
    /// Optional state/province/region code (e.g., "CA", "NY").
    /// </summary>
    public string? RegionCode { get; set; }

    /// <summary>
    /// Optional postal/ZIP code for postcode shipping rules and tax estimation.
    /// </summary>
    public string? PostalCode { get; set; }

    /// <summary>
    /// Optional city/town name.
    /// </summary>
    public string? TownCity { get; set; }

    /// <summary>
    /// Optional selected shipping option key (e.g., "so:{guid}" or "dyn:fedex:GROUND").
    /// </summary>
    public string? SelectedSelectionKey { get; set; }

    /// <summary>
    /// Optional per-group shipping option selections keyed by shipping GroupId.
    /// </summary>
    public Dictionary<Guid, string>? SelectedShippingOptions { get; set; }
}
