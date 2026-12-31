namespace Merchello.Core.Shipping.Dtos;

/// <summary>
/// Result DTO returned after batch-adding or bulk-updating flat-rate shipping costs.
/// </summary>
public class BatchShippingCostsResultDto
{
    public int CreatedCount { get; set; }
    public int UpdatedCount { get; set; }
    public int SkippedCount { get; set; }
    public List<ShippingCostDto> Costs { get; set; } = [];
}
