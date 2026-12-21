using Merchello.Core.Products.Models;

namespace Merchello.Core.Subscriptions.Models;

/// <summary>
/// Join entity linking a <see cref="ProductRoot"/> to a <see cref="SellingPlanGroup"/>.
/// </summary>
public class ProductRootSellingPlanGroup
{
    public Guid ProductRootId { get; set; }

    public virtual ProductRoot? ProductRoot { get; set; }

    public Guid SellingPlanGroupId { get; set; }

    public virtual SellingPlanGroup? SellingPlanGroup { get; set; }

    public int SortOrder { get; set; }

    public DateTime DateCreated { get; set; } = DateTime.UtcNow;
}
