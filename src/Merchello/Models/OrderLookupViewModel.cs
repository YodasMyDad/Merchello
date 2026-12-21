using Merchello.Core.Checkout.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Models;

/// <summary>
/// View model for the rate-limited Guest Order Lookup page (<c>/checkout/order-lookup</c>).
/// </summary>
public class OrderLookupViewModel
{
    public string OrderNumber { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string? ErrorMessage { get; set; }
    public bool IsRateLimited { get; set; }
    public CheckoutSettings CheckoutSettings { get; set; } = new();
    public StoreSettings StoreSettings { get; set; } = new();
    public string Culture { get; set; } = "en";
    public bool IsRightToLeft { get; set; }
    public Dictionary<string, string> LocalizedStrings { get; set; } = [];
    public string CheckoutBaseUrl { get; set; } = "/checkout";
    public string StoreHomeUrl { get; set; } = "/";
}
