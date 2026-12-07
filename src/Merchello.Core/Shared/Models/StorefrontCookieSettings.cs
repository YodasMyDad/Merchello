using Microsoft.AspNetCore.Http;

namespace Merchello.Core.Shared.Models;

/// <summary>
/// Cookie policy settings for Merchello storefront and checkout cookies
/// (MerchBasketId, Merchello.ShippingCountry, Merchello.ShippingRegion, Merchello.Currency,
/// Merchello.ConfirmationToken, and Google Auto Discount).
/// </summary>
public class StorefrontCookieSettings
{
    /// <summary>
    /// Optional SameSite mode override for all Merchello storefront/checkout cookies (and ASP.NET Core Session cookie).
    /// When null (default), Merchello uses Lax for basket/preference cookies and Strict for ConfirmationToken.
    /// Set to <see cref="SameSiteMode.None"/> (requires HTTPS) when hosting a cross-site headless SPA.
    /// </summary>
    public SameSiteMode? SameSite { get; set; }

    /// <summary>
    /// Optional cookie domain (e.g., ".example.com") for sharing cookies across subdomains
    /// such as shop.example.com and api.example.com.
    /// </summary>
    public string? Domain { get; set; }

    /// <summary>
    /// Cookie path. Defaults to "/".
    /// </summary>
    public string Path { get; set; } = "/";
}
