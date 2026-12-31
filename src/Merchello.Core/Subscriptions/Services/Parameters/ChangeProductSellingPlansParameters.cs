namespace Merchello.Core.Subscriptions.Services.Parameters;

/// <summary>
/// Parameters for adding or removing single selling plan groups of a product.
/// </summary>
public class ChangeProductSellingPlansParameters
{
    public required Guid ProductRootId { get; init; }

    public IReadOnlyCollection<Guid> AddSellingPlanGroupIds { get; init; } = [];

    public IReadOnlyCollection<Guid> RemoveSellingPlanGroupIds { get; init; } = [];
}
