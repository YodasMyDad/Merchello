namespace Merchello.Core.Products.Dtos;

public class ProductBundleComponentInputDto
{
    public Guid ComponentProductId { get; set; }
    public int Quantity { get; set; } = 1;
    public bool IsOptional { get; set; }
    public decimal? PriceAdjustment { get; set; }
    public int SortOrder { get; set; }
}
