namespace Merchello.Core.Customers.Dtos;

public class CustomerShipmentDto
{
    public Guid Id { get; set; }
    public string? TrackingNumber { get; set; }
    public string? Carrier { get; set; }
    public string? TrackingUrl { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTime? DateShipped { get; set; }
    public List<string> Items { get; set; } = [];
}
