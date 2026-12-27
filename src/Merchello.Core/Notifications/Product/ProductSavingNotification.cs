using Merchello.Core.Notifications.Base;
using Merchello.Core.Products.Models;

namespace Merchello.Core.Notifications.Product;

/// <summary>
/// Notification published before a ProductRoot is saved/updated.
/// Handlers can modify the entity (including variants, extended data, collections, tags, and warehouses) or cancel the operation.
/// </summary>
/// <remarks>
/// Common use cases:
/// - Validate pricing rules (margin requirements, price floors)
/// - Auto-generate SEO metadata or slugs
/// - Enforce product data consistency rules
/// Published outside the database write transaction so handlers can perform validation or external lookups without blocking concurrent writes.
/// </remarks>
public class ProductSavingNotification(ProductRoot product)
    : MerchelloCancelableNotification<ProductRoot>(product)
{
    /// <summary>
    /// The product being saved.
    /// </summary>
    public ProductRoot Product => Entity;
}
