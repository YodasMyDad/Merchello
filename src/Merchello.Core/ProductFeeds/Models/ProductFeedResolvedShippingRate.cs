namespace Merchello.Core.ProductFeeds.Models;

public class ProductFeedResolvedShippingRate
{
    public string CountryCode { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    public decimal CostConverted { get; set; }
    public string CostFormatted { get; set; } = string.Empty;
    public int? MinTransitDays { get; set; }
    public int? MaxTransitDays { get; set; }
}
