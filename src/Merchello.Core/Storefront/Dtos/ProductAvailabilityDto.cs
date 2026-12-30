namespace Merchello.Core.Storefront.Dtos;

/// <summary>
/// Product availability for a specific location
/// </summary>
public class ProductAvailabilityDto
{
    public bool CanShipToLocation { get; set; }
    public bool HasStock { get; set; }
    public int AvailableStock { get; set; }
    public string? Message { get; set; }
    public bool ShowStockLevels { get; set; }

    /// <summary>
    /// Stock up to this number counts as low. Only sent when the store shows its stock levels.
    /// </summary>
    public int? LowStockThreshold { get; set; }

    public bool IsBackorder { get; set; }
    public bool IsPreOrder { get; set; }
    public DateTime? ExpectedReleaseDateUtc { get; set; }
    public bool AllowBackorder { get; set; }
    public int? MaxOrderableQuantity { get; set; }
}
