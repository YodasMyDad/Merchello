namespace Merchello.Widgets.Models;

/// <summary>
/// View model for the <c>MerchelloGiftCardBalance</c> Razor widget.
/// </summary>
public class MerchelloGiftCardBalanceViewModel
{
    public string ApiBase { get; init; } = "/api/merchello/checkout/gift-cards";
    public string Heading { get; init; } = "Check Gift Card Balance";
    public bool ShowPin { get; init; } = true;
    public bool RequirePin { get; init; }
    public string? StoreKey { get; init; }
    public bool IncludeScript { get; init; }
    public string? CssClass { get; init; }
}
