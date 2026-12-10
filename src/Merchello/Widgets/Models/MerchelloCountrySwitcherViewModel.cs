namespace Merchello.Widgets.Models;

/// <summary>
/// View model for the <c>MerchelloCountrySwitcher</c> Razor widget.
/// </summary>
public class MerchelloCountrySwitcherViewModel
{
    public string ApiBase { get; init; } = "/api/merchello/storefront";
    public string? StoreKey { get; init; }
    public bool ReloadOnChange { get; init; } = true;
    public bool Compact { get; init; }
    public string Appearance { get; init; } = "default";
    public bool IncludeScript { get; init; }
    public string? CssClass { get; init; }
}
