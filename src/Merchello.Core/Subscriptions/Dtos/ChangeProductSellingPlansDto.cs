namespace Merchello.Core.Subscriptions.Dtos;

/// <summary>
/// Request payload for adding or removing single selling plan groups of a product. Groups that are not named stay as they are.
/// </summary>
public class ChangeProductSellingPlansDto
{
    public List<Guid> AddSellingPlanGroupIds { get; set; } = [];

    public List<Guid> RemoveSellingPlanGroupIds { get; set; } = [];
}
