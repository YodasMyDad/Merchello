namespace Merchello.Core.Storefront.Dtos;

/// <summary>
/// Availability status for a basket item
/// </summary>
public class BasketItemAvailabilityDto
{
    public bool CanShipToLocation { get; set; }
    public bool HasStock { get; set; }
    public string? Message { get; set; }
    public bool IsBackorder { get; set; }
    public bool IsPreOrder { get; set; }
    public DateTime? ExpectedReleaseDateUtc { get; set; }
}
