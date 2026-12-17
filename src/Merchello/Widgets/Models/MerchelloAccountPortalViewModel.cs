namespace Merchello.Widgets.Models;

/// <summary>
/// View model for the <c>MerchelloAccountPortal</c> Razor widget.
/// </summary>
public class MerchelloAccountPortalViewModel
{
    public string ApiBase { get; init; } = "/api/merchello/account";
    public string LoginUrl { get; init; } = "/login";
    public string? ReturnUrl { get; init; }
    public string? LogoutRedirectUrl { get; init; }
    public string CheckoutUrl { get; init; } = "/checkout";
    public string? StoreKey { get; init; }
    public int? OrdersPageSize { get; init; }
    public string? Culture { get; init; }
    public bool IncludeScript { get; init; }
    public string? CssClass { get; init; }
}
