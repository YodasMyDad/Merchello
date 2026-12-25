using Merchello.Core.Storefront.Models;

namespace Merchello.Widgets.Models;

/// <summary>
/// View model for the <c>MerchelloStorefrontHead</c> Razor widget.
/// Provides store routing, display currency, and optional storefront widget bundle links.
/// </summary>
public class MerchelloStorefrontHeadViewModel
{
    public required StorefrontCurrencyContext Currency { get; init; }
    public string? StoreId { get; init; }
    public string? StoreKey { get; init; }
    public string PathPrefix { get; init; } = string.Empty;
    public string HomeUrl { get; init; } = "/";
    public string? BasketUrl { get; init; }
    public string CheckoutUrl { get; init; } = "/checkout";
    public bool IncludeScripts { get; init; } = true;
    public bool IncludeStyles { get; init; } = true;
    public IReadOnlyList<string> ScriptUrls { get; init; } = [];
    public string StylesheetUrl { get; init; } = MerchelloAssets.WithVersion("/App_Plugins/Merchello/css/widgets.css");
    public string Culture { get; init; } = "en";
    public string Direction { get; init; } = "ltr";
}
