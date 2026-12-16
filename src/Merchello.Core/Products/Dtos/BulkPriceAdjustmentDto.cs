using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Dtos;

public class BulkPriceAdjustmentDto
{
    public BulkPriceAdjustmentMode Mode { get; set; } = BulkPriceAdjustmentMode.SetFixed;
    public decimal Value { get; set; }
}
