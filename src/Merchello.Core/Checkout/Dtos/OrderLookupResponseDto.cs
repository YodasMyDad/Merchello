namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Response payload for headless Guest Order Lookup API calls.
/// </summary>
public class OrderLookupResponseDto
{
    public bool Found { get; set; }
    public string? OrderStatusUrl { get; set; }
    public OrderStatusViewDto? Order { get; set; }
    public string? Message { get; set; }
}
