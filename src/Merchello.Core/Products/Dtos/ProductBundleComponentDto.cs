namespace Merchello.Core.Products.Dtos;

public class ProductBundleComponentDto
{
    public Guid Id { get; set; }
    public Guid BundleProductId { get; set; }
    public Guid ComponentProductId { get; set; }
    public string ComponentName { get; set; } = string.Empty;
    public string? ComponentProductRootName { get; set; }
    public string ComponentSku { get; set; } = string.Empty;
    public string? ComponentProductUrl { get; set; }
    public string? ComponentImageUrl { get; set; }
    public bool ComponentAvailableForPurchase { get; set; } = true;
    public bool ComponentInStock { get; set; } = true;
    public decimal ComponentPrice { get; set; }
    public decimal ComponentCostOfGoods { get; set; }
    public int Quantity { get; set; } = 1;
    public bool IsOptional { get; set; }
    public decimal? PriceAdjustment { get; set; }
    public int SortOrder { get; set; }
}
