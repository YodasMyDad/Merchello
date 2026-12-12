namespace Merchello.Core.Settings.Dtos;

public class StoreDetailDto : StoreSummaryDto
{
    public string StoreName { get; set; } = string.Empty;
    public string? StoreEmail { get; set; }
    public string? StoreWebsiteUrl { get; set; }
    public List<StoreDomainDto> Domains { get; set; } = [];
    public List<Guid> AssignedProductRootIds { get; set; } = [];
    public List<StoreAssignedProductSummaryDto> AssignedProducts { get; set; } = [];
    public List<Guid> AssignedWarehouseIds { get; set; } = [];
    public List<StoreProviderOverrideSummaryDto> ProviderOverrides { get; set; } = [];
}
