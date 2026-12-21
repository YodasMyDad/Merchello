namespace Merchello.Core.Shipping.Models;

public class ShippingSelectionResult
{
    public List<WarehouseShippingGroup> WarehouseGroups { get; set; } = [];
    public List<ShippingOptionInfo> AvailablePickupLocations { get; set; } = [];
    public List<string> Errors { get; set; } = [];
    public List<string> StockErrors { get; set; } = [];
    public bool Success => Errors.Count == 0;
    public decimal SubTotal { get; set; }
    public decimal Tax { get; set; }
    public decimal Total { get; set; }
}

