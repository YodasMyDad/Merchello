using Merchello.Core.Products.Models;

namespace Merchello.Core.Settings.Models;

/// <summary>
/// Optional store-to-product visibility mapping. When a store has RestrictCatalogToAssignedProducts = false
/// or zero rows, it inherits the entire catalog with zero setup friction.
/// </summary>
public class MerchelloStoreProduct
{
    public Guid StoreId { get; set; }

    public MerchelloStore? Store { get; set; }

    public Guid ProductRootId { get; set; }

    public ProductRoot? ProductRoot { get; set; }

    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;
}
