namespace Merchello.Core.BackInStock.Dtos;

public class BackInStockSummaryDto
{
    public bool IsEnabled { get; set; } = true;
    public bool HasEnabledEmailTemplate { get; set; } = true;
    public int ActiveCount { get; set; }
    public int NotifiedLast30DaysCount { get; set; }
    public int UniqueProductsWaitingCount { get; set; }
    public List<BackInStockWaitingProductDto> TopWaitingProducts { get; set; } = [];
}
