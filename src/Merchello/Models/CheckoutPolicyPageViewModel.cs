using Merchello.Core.Checkout.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Models;

/// <summary>
/// View model for standalone checkout policy pages (e.g. Refund Policy, Shipping Policy).
/// </summary>
public class CheckoutPolicyPageViewModel
{
    /// <summary>
    /// Policy key (e.g. "refund-policy" or "shipping-policy").
    /// </summary>
    public string PolicyKey { get; init; } = string.Empty;

    /// <summary>
    /// Localization key for the page heading/title.
    /// </summary>
    public string TitleLocalizationKey { get; init; } = string.Empty;

    /// <summary>
    /// Fallback English page heading/title.
    /// </summary>
    public string FallbackTitle { get; init; } = string.Empty;

    /// <summary>
    /// Rendered HTML from DB-backed store policy rich text content, if configured.
    /// </summary>
    public string? RenderedHtml { get; set; }

    /// <summary>
    /// Fallback checkout partial view name when DB-backed policy content is blank.
    /// </summary>
    public string FallbackPartialName { get; init; } = string.Empty;

    /// <summary>
    /// Resolved runtime checkout branding settings.
    /// </summary>
    public CheckoutSettings? CheckoutSettings { get; set; }

    /// <summary>
    /// Resolved runtime store settings.
    /// </summary>
    public StoreSettings? StoreSettings { get; set; }

    /// <summary>
    /// Culture code for localization.
    /// </summary>
    public string Culture { get; set; } = "en";

    /// <summary>
    /// Whether the active culture uses right-to-left text direction.
    /// </summary>
    public bool IsRightToLeft { get; set; }

    /// <summary>
    /// Localized checkout strings for the view.
    /// </summary>
    public Dictionary<string, string> LocalizedStrings { get; set; } = [];

    /// <summary>
    /// Base checkout URL for the active store (e.g. "/checkout" or "/uk/checkout").
    /// </summary>
    public string CheckoutBaseUrl { get; init; } = "/checkout";

    /// <summary>
    /// Base home URL for the active store (e.g. "/" or "/uk/").
    /// </summary>
    public string StoreHomeUrl { get; init; } = "/";
}
