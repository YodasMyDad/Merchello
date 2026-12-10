using Merchello.Core.Products.Models;

namespace Merchello.Widgets.Models;

/// <summary>
/// View model for the <c>MerchelloPrice</c> Razor widget.
/// Renders gross/net tax-aware, multi-currency formatted product pricing.
/// </summary>
public class MerchelloPriceViewModel
{
    public required ProductDisplayPrice DisplayPrice { get; init; }
    public required string FormattedPrice { get; init; }
    public string? FormattedCompareAtPrice { get; init; }
    public bool IsOnSale => DisplayPrice.CompareAtAmount.HasValue && DisplayPrice.CompareAtAmount.Value > DisplayPrice.Amount;
    public bool ShowCompareAt { get; init; } = true;
    public bool ShowTaxNote { get; init; } = true;
    public string? CssClass { get; init; }
}
