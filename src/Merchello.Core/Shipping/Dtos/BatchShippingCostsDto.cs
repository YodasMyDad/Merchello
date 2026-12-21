namespace Merchello.Core.Shipping.Dtos;

/// <summary>
/// Request DTO for adding or bulk-updating flat-rate shipping costs across multiple destinations in one atomic operation.
/// </summary>
public class BatchShippingCostsDto
{
    /// <summary>
    /// Destination country codes (ISO 3166-1 alpha-2 or "*" for All Destinations).
    /// </summary>
    public List<string> CountryCodes { get; set; } = [];

    /// <summary>
    /// Optional subdivision code (applied only when a single non-wildcard country is selected).
    /// </summary>
    public string? RegionCode { get; set; }

    /// <summary>
    /// Shipping cost in store currency (0 = free shipping for the listed destinations).
    /// </summary>
    public decimal Cost { get; set; }

    /// <summary>
    /// When true, updates matching existing destination costs instead of skipping them.
    /// </summary>
    public bool UpdateExisting { get; set; }
}
