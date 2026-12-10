namespace Merchello.Widgets.Models;

/// <summary>
/// View model for the <c>MerchelloProductAvailability</c> Razor widget.
/// </summary>
public class MerchelloProductAvailabilityViewModel
{
    public Guid ProductId { get; init; }
    public int Quantity { get; init; } = 1;
    public bool ShowStockCount { get; init; } = true;
    public string ApiBase { get; init; } = "/api/merchello/storefront";
    public string? StoreKey { get; init; }
    public bool IncludeScript { get; init; }
    public string? CssClass { get; init; }
}
