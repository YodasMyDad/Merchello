namespace Merchello.Widgets.Models;

/// <summary>
/// View model for the <c>MerchelloMiniCart</c> Razor widget.
/// </summary>
public class MerchelloMiniCartViewModel
{
    public string ApiBase { get; init; } = "/api/merchello/storefront";
    public string CheckoutUrl { get; init; } = "/checkout";
    public string? BasketUrl { get; init; }
    public string? StoreKey { get; init; }
    public bool ShowTrigger { get; init; } = true;
    public string TriggerLabel { get; init; } = "Cart";
    public bool OpenOnAdd { get; init; }
    public bool ShowPromoCode { get; init; } = true;
    public decimal FreeShippingThreshold { get; init; }
    public bool IncludeScript { get; init; }
    public string? CssClass { get; init; }
}
