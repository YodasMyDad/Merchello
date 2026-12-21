namespace Merchello.Core.Subscriptions.Dtos;

public class ProductSellingPlansDto
{
    public Guid ProductRootId { get; set; }
    public bool AllowOneTimePurchase { get; set; } = true;
    public bool RequiresSellingPlan { get; set; }
    public List<Guid> AssignedGroupIds { get; set; } = [];
    public List<SellingPlanGroupDto> AssignedGroups { get; set; } = [];
    public List<SellingPlanGroupDto> AvailableGroups { get; set; } = [];
}
