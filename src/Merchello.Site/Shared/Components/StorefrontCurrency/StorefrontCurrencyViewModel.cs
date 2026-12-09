using Merchello.Core.Storefront.Models;

namespace Merchello.Site.Shared.Components.StorefrontCurrency;

public class StorefrontCurrencyViewModel
{
    public required StorefrontCurrencyContext Currency { get; init; }
    public string? StoreId { get; init; }
    public string? StoreKey { get; init; }
    public string PathPrefix { get; init; } = string.Empty;
    public string HomeUrl { get; init; } = "/";
    public string BasketUrl { get; init; } = "/basket";
    public string CheckoutUrl { get; init; } = "/checkout";
}
