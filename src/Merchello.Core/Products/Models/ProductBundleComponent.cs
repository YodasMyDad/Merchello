using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Products.Models;

/// <summary>
/// Defines a component variant inside a bundle/composite product (P5.2).
/// </summary>
public class ProductBundleComponent
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public Guid BundleProductId { get; set; }
    public virtual Product? BundleProduct { get; set; }

    public Guid ComponentProductId { get; set; }
    public virtual Product? ComponentProduct { get; set; }

    public int Quantity { get; set; } = 1;

    public bool IsOptional { get; set; }

    public decimal? PriceAdjustment { get; set; }

    public int SortOrder { get; set; }
}
