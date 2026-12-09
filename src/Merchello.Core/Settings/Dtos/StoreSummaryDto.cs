using Merchello.Core.Settings.Models;

namespace Merchello.Core.Settings.Dtos;

public class StoreSummaryDto
{
    public Guid Id { get; set; }
    public string StoreKey { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string StoreCurrencyCode { get; set; } = "USD";
    public string StoreCurrencySymbol { get; set; } = "$";
    public string? DefaultShippingCountry { get; set; }
    public StoreMode StoreMode { get; set; }
    public bool IsDefault { get; set; }
    public bool IsActive { get; set; }
    public int SortOrder { get; set; }
    public int DomainCount { get; set; }
    public List<string> DomainSummaries { get; set; } = [];
    public bool RestrictCatalogToAssignedProducts { get; set; }
    public bool RestrictWarehousesToAssigned { get; set; }
    public List<Guid> AllowedUserGroupKeys { get; set; } = [];
    public DateTime DateCreatedUtc { get; set; }
    public DateTime DateUpdatedUtc { get; set; }
}
