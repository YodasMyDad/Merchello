namespace Merchello.Core.Subscriptions.Dtos;

public class SellingPlanGroupDto
{
    public Guid Id { get; set; }
    public Guid? StoreId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? MerchantCode { get; set; }
    public string? Description { get; set; }
    public bool AllowOneTimePurchase { get; set; } = true;
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }
    public int AssignedProductCount { get; set; }
    public List<SellingPlanDto> SellingPlans { get; set; } = [];
    public DateTime DateCreated { get; set; }
    public DateTime DateUpdated { get; set; }
}
