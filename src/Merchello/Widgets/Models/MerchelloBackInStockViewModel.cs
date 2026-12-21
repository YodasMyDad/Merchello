namespace Merchello.Widgets.Models;

/// <summary>
/// View model for the <c>MerchelloBackInStock</c> Razor widget.
/// </summary>
public class MerchelloBackInStockViewModel
{
    public Guid ProductId { get; init; }
    public string? Email { get; init; }
    public string ApiBase { get; init; } = "/api/merchello/storefront";
    public string? StoreKey { get; init; }
    public string? Culture { get; init; }
    public bool IncludeScript { get; init; }
    public string? CssClass { get; init; }
}
