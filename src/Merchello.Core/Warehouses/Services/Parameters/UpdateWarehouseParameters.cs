using Merchello.Core.Locality.Models;
using Merchello.Core.Warehouses.Models;

namespace Merchello.Core.Warehouses.Services.Parameters;

public class UpdateWarehouseParameters
{
    public required Guid WarehouseId { get; set; }
    public string? Name { get; set; }
    public string? Code { get; set; }
    public Guid? SupplierId { get; set; }
    public bool ShouldClearSupplierId { get; set; }
    public Address? Address { get; set; }
    public string? AutomationMethod { get; set; }
    public Dictionary<string, object>? ExtendedData { get; set; }
    public Guid? FulfilmentProviderConfigurationId { get; set; }
    public bool ShouldClearFulfilmentProviderId { get; set; }
    public bool? AllowLocalPickup { get; set; }
    public string? PickupInstructions { get; set; }
    public string? ExpectedReadyTimeLabel { get; set; }
    public List<WarehousePickupHoursEntry>? PickupOperatingHours { get; set; }
}

