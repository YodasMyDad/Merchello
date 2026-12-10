namespace Merchello.Widgets.Models;

/// <summary>
/// View model for the <c>MerchelloAddToCart</c> Razor widget.
/// </summary>
public class MerchelloAddToCartViewModel
{
    public Guid ProductId { get; init; }
    public int Quantity { get; init; } = 1;
    public bool ShowQuantity { get; init; }
    public string Label { get; init; } = "Add to Cart";
    public string AddedLabel { get; init; } = "Added!";
    public string SoldOutLabel { get; init; } = "Out of Stock";
    public bool Disabled { get; init; }
    public bool OpenCart { get; init; } = true;
    public string ApiBase { get; init; } = "/api/merchello/storefront";
    public string? StoreKey { get; init; }
    public bool IncludeScript { get; init; }
    public string? CssClass { get; init; }
}
