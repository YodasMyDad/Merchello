using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Models;

/// <summary>
/// Canonical product snapshot returned by <see cref="Services.Interfaces.IProductAdapter"/> so Merchello checkout,
/// pricing, and storefront flows can operate seamlessly over either Merchello's DB catalog or an external ERP/PIM source (P5.3).
/// </summary>
public class ProductAdapterSnapshot
{
    public Guid ProductId { get; init; }
    public Guid ProductRootId { get; init; }
    public string Sku { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string RootName { get; init; } = string.Empty;
    public decimal UnitPriceInStoreCurrency { get; init; }
    public decimal? CompareAtPriceInStoreCurrency { get; init; }
    public decimal CostOfGoods { get; init; }
    public Guid? TaxGroupId { get; init; }
    public bool IsTaxable { get; init; } = true;
    public bool IsAvailableForPurchase { get; init; } = true;
    public bool IsDigitalProduct { get; init; }
    public bool IsSubscriptionProduct { get; init; }
    public ProductStatus Status { get; init; } = ProductStatus.Active;
    public string? ImageUrl { get; init; }
    public Dictionary<string, object> Metadata { get; init; } = [];
}
