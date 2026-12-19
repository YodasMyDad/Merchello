using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Subscriptions.Models;

/// <summary>
/// Reusable Subscribe &amp; Save selling plan group that can be assigned to one or more <see cref="Products.Models.ProductRoot"/>s.
/// </summary>
public class SellingPlanGroup
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public Guid? StoreId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? MerchantCode { get; set; }

    public string? Description { get; set; }

    /// <summary>
    /// When <see langword="true"/>, shoppers can purchase linked products as a one-time order OR via any active plan in this group.
    /// When <see langword="false"/>, linked products require selecting a selling plan (unless another linked group permits one-time purchases).
    /// </summary>
    public bool AllowOneTimePurchase { get; set; } = true;

    public bool IsActive { get; set; } = true;

    public int SortOrder { get; set; }

    public DateTime DateCreated { get; set; } = DateTime.UtcNow;

    public DateTime DateUpdated { get; set; } = DateTime.UtcNow;

    public virtual ICollection<SellingPlan> SellingPlans { get; set; } = [];

    public virtual ICollection<ProductRootSellingPlanGroup> ProductRootLinks { get; set; } = [];
}
