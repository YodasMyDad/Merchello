using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Dtos;

public class ProductBundleConfigDto
{
    public Guid ProductId { get; set; }
    public bool IsBundle { get; set; }
    public BundleFulfilmentMode FulfilmentMode { get; set; } = BundleFulfilmentMode.PrePacked;
    public decimal ComputedComponentCogs { get; set; }
    public int? ComputedAvailableStock { get; set; }
    public List<ProductBundleComponentDto> Components { get; set; } = [];

    /// <summary>
    /// How many more parts the bundle has that the selected store does not list. Saving the bundle in this store keeps them.
    /// </summary>
    public int HiddenComponentCount { get; set; }
}
