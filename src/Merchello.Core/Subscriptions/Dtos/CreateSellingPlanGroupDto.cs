namespace Merchello.Core.Subscriptions.Dtos;

public class CreateSellingPlanGroupDto
{
    public string Name { get; set; } = string.Empty;
    public string? MerchantCode { get; set; }
    public string? Description { get; set; }
    public bool AllowOneTimePurchase { get; set; } = true;
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }
    public List<CreateSellingPlanDto> SellingPlans { get; set; } = [];
}
