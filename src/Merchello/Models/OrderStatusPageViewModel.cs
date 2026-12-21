using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Models;

/// <summary>
/// View model for the persistent HMAC-signed guest order status &amp; tracking page (<c>/checkout/order-status/{token}</c>).
/// </summary>
public class OrderStatusPageViewModel
{
    public OrderStatusViewDto? Order { get; set; }
    public bool IsRateLimited { get; set; }
    public CheckoutSettings CheckoutSettings { get; set; } = new();
    public StoreSettings StoreSettings { get; set; } = new();
    public string Culture { get; set; } = "en";
    public bool IsRightToLeft { get; set; }
    public Dictionary<string, string> LocalizedStrings { get; set; } = [];
    public string CheckoutBaseUrl { get; set; } = "/checkout";
    public string OrderLookupUrl { get; set; } = "/checkout/order-lookup";
    public string StoreHomeUrl { get; set; } = "/";
}
