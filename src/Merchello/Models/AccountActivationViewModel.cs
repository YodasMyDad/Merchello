using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Models;

/// <summary>
/// View model for the storefront customer account activation page (<c>/account/activate</c>).
/// </summary>
public class AccountActivationViewModel
{
    public string Token { get; set; } = string.Empty;
    public bool TokenValid { get; set; }
    public CustomerAccountActivationStatus Status { get; set; }
    public string? MaskedEmail { get; set; }
    public string? ErrorMessage { get; set; }
    public string? ErrorMessageKey { get; set; }
    public DateTime? ExpiresUtc { get; set; }
    public CheckoutSettings? CheckoutSettings { get; set; }
    public StoreSettings? StoreSettings { get; set; }
    public string Culture { get; set; } = "en";
    public Dictionary<string, string> LocalizedStrings { get; set; } = [];
    public string CheckoutBaseUrl { get; set; } = "/checkout";
    public string StoreHomeUrl { get; set; } = "/";
    public string ActivateActionUrl { get; set; } = "/account/activate";
    public string AccountUrl { get; set; } = "/account";
    public string AntiForgeryToken { get; set; } = string.Empty;
    public string AntiForgeryHeaderName { get; set; } = "RequestVerificationToken";
}
