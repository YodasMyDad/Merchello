using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Dtos;

public class BulkCompareAtPriceAdjustmentDto
{
    public BulkCompareAtPriceMode Mode { get; set; } = BulkCompareAtPriceMode.SetFixed;
    public decimal? Value { get; set; }
    public bool? SetOnSale { get; set; }
}
