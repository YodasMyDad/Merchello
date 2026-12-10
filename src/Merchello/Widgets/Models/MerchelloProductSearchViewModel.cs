namespace Merchello.Widgets.Models;

/// <summary>
/// View model for the <c>MerchelloProductSearch</c> Razor widget.
/// </summary>
public class MerchelloProductSearchViewModel
{
    public string ApiBase { get; init; } = "/api/merchello/storefront/catalog";
    public string? StoreKey { get; init; }
    public string? StorePrefix { get; init; }
    public string Placeholder { get; init; } = "Search products...";
    public string? ResultsUrl { get; init; }
    public int MaxResults { get; init; } = 6;
    public bool ShowSuggestions { get; init; } = true;
    public bool IncludeScript { get; init; }
    public string? CssClass { get; init; }
}
