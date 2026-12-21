namespace Merchello.Core.Settings.Dtos;

public class AccessibleStoresResponseDto
{
    public bool IsMultiStore { get; set; }
    public bool CanSwitchStores { get; set; }
    public bool CanViewAllStores { get; set; }
    public bool HasAccessToAllActiveStores { get; set; }
    public Guid? DefaultStoreId { get; set; }
    public List<StoreSummaryDto> Stores { get; set; } = [];
}
