namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Request payload for looking up an order by order/invoice number and customer email address.
/// </summary>
public class OrderLookupRequestDto
{
    public required string OrderNumber { get; set; }
    public required string Email { get; set; }
}
