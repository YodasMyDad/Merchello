namespace Merchello.Core.Storefront.Dtos;

/// <summary>
/// Simple basket count response
/// </summary>
public class BasketCountDto
{
    public int ItemCount { get; set; }
    public decimal Total { get; set; }
    public string? FormattedTotal { get; set; }
    public decimal DisplayTotal { get; set; }
    public string? FormattedDisplayTotal { get; set; }
    public string? DisplayCurrencyCode { get; set; }
    public string? DisplayCurrencySymbol { get; set; }
}
