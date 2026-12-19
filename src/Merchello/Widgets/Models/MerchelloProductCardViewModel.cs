using Merchello.Core.Products.Models;

namespace Merchello.Widgets.Models;

/// <summary>
/// View model for the <c>MerchelloProductCard</c> Razor widget.
/// </summary>
public class MerchelloProductCardViewModel
{
    public Guid ProductId { get; init; }
    public Guid ProductRootId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Sku { get; init; }
    public string? ProductTypeName { get; init; }
    public bool IsDigitalProduct { get; init; }
    public bool IsSubscriptionProduct { get; init; }
    public bool RequiresSellingPlan { get; init; }
    public bool IsBundle { get; init; }
    public bool OnSale { get; init; }
    public bool CanPurchase { get; init; }
    public bool HasMultipleVariants { get; init; }
    public int? DiscountPercentage { get; init; }
    public string? ImageUrl { get; init; }
    public string ProductUrl { get; init; } = "/";
    public string HeadingTag { get; init; } = "h3";
    public ProductDisplayPrice? DisplayPrice { get; init; }
    public string? FormattedPrice { get; init; }
    public string? FormattedCompareAtPrice { get; init; }
    public bool ShowTaxNote { get; init; } = true;
    public bool ShowAddToCart { get; init; }
    public bool OpenCartOnAdd { get; init; } = true;
    public string? StoreKey { get; init; }
    public string? CssClass { get; init; }
}
