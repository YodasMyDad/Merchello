namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Store-scoped dynamic filter option lists for the Backoffice Orders List cockpit.
/// </summary>
public class OrderFilterOptionsDto
{
    public List<string> Channels { get; set; } = [];
    public List<string> SourceTypes { get; set; } = [];
    public List<string> Currencies { get; set; } = [];
    public List<string> Tags { get; set; } = [];
    public List<OrderFilterWarehouseOptionDto> Warehouses { get; set; } = [];
    public List<OrderFilterCustomStatusOptionDto> CustomOrderStatuses { get; set; } = [];
    public List<OrderFilterProviderOptionDto> PaymentProviders { get; set; } = [];
}
