namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Add-on attached to a shippable fulfillment line item (shown to warehouse packers).
/// </summary>
public class FulfillmentAddonDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Sku { get; set; }
    public int Quantity { get; set; }
}
