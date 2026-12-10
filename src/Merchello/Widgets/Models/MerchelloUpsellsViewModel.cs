namespace Merchello.Widgets.Models;

/// <summary>
/// View model for the <c>MerchelloUpsells</c> Razor widget.
/// </summary>
public class MerchelloUpsellsViewModel
{
    public string ApiBase { get; init; } = "/api/merchello/storefront";
    public Guid? ProductId { get; init; }
    public string Location { get; init; } = "basket";
    public bool ShowAddToCart { get; init; } = true;
    public bool OpenCartOnAdd { get; init; } = true;
    public string? StoreKey { get; init; }
    public string? StorePrefix { get; init; }
    public bool IncludeScript { get; init; }
    public string? CssClass { get; init; }
}
