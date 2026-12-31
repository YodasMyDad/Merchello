using Merchello.Core.AddressLookup.Dtos;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Shared.Dtos;
using Merchello.Core.Shared.Models;
using Merchello.Core.Upsells.Dtos;

namespace Merchello.Models;

/// <summary>
/// View model for checkout pages.
/// Passed to Razor views to render the checkout UI.
/// </summary>
public class CheckoutViewModel
{
    public CheckoutViewModel(
        CheckoutStep step,
        CheckoutSettings settings,
        StoreSettings store,
        Basket? basket = null,
        CheckoutSession? session = null,
        IReadOnlyCollection<CountryDto>? billingCountries = null,
        IReadOnlyCollection<CountryDto>? shippingCountries = null,
        IReadOnlyCollection<ShippingGroupDto>? shippingGroups = null,
        OrderConfirmationDto? confirmation = null)
    {
        Step = step;
        Settings = settings;
        Store = store;
        Basket = basket;
        Session = session;
        BillingCountries = billingCountries ?? [];
        ShippingCountries = shippingCountries ?? [];
        ShippingGroups = shippingGroups ?? [];
        Confirmation = confirmation;
    }

    /// <summary>
    /// The current checkout step.
    /// </summary>
    public CheckoutStep Step { get; }

    /// <summary>
    /// Checkout branding and configuration settings.
    /// </summary>
    public CheckoutSettings Settings { get; }

    /// <summary>
    /// Store identity and contact information.
    /// </summary>
    public StoreSettings Store { get; }

    /// <summary>
    /// The shopping basket (null if no basket exists).
    /// </summary>
    public Basket? Basket { get; }

    /// <summary>
    /// The checkout session tracking progress (null if not started).
    /// </summary>
    public CheckoutSession? Session { get; }

    /// <summary>
    /// Available countries for billing address (all countries, no restrictions).
    /// </summary>
    public IReadOnlyCollection<CountryDto> BillingCountries { get; }

    /// <summary>
    /// Available countries for shipping address (only countries we can ship to).
    /// </summary>
    public IReadOnlyCollection<CountryDto> ShippingCountries { get; }

    /// <summary>
    /// Shipping groups with available options (for Shipping step).
    /// </summary>
    public IReadOnlyCollection<ShippingGroupDto> ShippingGroups { get; }

    /// <summary>
    /// Order confirmation data (for Confirmation step).
    /// </summary>
    public OrderConfirmationDto? Confirmation { get; }

    /// <summary>
    /// Whether the basket has items.
    /// </summary>
    public bool HasItems => Basket is not null && Basket.LineItems.Count > 0;

    /// <summary>
    /// CSS class for logo position.
    /// </summary>
    public string LogoPositionClass => Settings.LogoPosition switch
    {
        LogoPosition.Left => "justify-start",
        LogoPosition.Center => "justify-center",
        LogoPosition.Right => "justify-end",
        _ => "justify-start"
    };

    /// <summary>
    /// Default country code for single-page checkout initialization.
    /// </summary>
    public string? DefaultCountryCode { get; init; }

    /// <summary>
    /// Default state/region code for single-page checkout initialization.
    /// </summary>
    public string? DefaultStateCode { get; init; }

    /// <summary>
    /// Whether this is a single-page checkout view.
    /// </summary>
    public bool IsSinglePageCheckout { get; init; }

    /// <summary>
    /// Customer's selected display currency code (e.g., "GBP").
    /// </summary>
    public string? DisplayCurrencyCode { get; init; }

    /// <summary>
    /// Customer's selected display currency symbol (e.g., "£").
    /// </summary>
    public string? DisplayCurrencySymbol { get; init; }

    /// <summary>
    /// Exchange rate from store currency to display currency.
    /// </summary>
    public decimal ExchangeRate { get; init; } = 1m;

    /// <summary>
    /// Number of decimal places for the display currency (e.g., 2 for GBP, 0 for JPY).
    /// Used for proper formatting in views.
    /// </summary>
    public int CurrencyDecimalPlaces { get; init; } = 2;

    /// <summary>
    /// Whether to show the discount code input.
    /// True when there are active code-based discounts available.
    /// </summary>
    public bool ShowDiscountCode { get; init; }

    /// <summary>
    /// Whether the current user is logged in as a member.
    /// Used to hide the "Create an account" option for already-logged-in users.
    /// </summary>
    public bool IsLoggedIn { get; init; }

    /// <summary>
    /// The logged-in member's email address.
    /// Used to auto-populate the email field when the basket doesn't have one yet.
    /// </summary>
    public string? MemberEmail { get; init; }

    /// <summary>
    /// Whether the basket contains any digital products.
    /// When true, account creation is required for checkout.
    /// </summary>
    public bool HasDigitalProducts { get; init; }

    /// <summary>
    /// Pre-serialized line items JSON for analytics tracking.
    /// Set by the controller to avoid JSON serialization in views.
    /// </summary>
    public string? LineItemsJson { get; init; }

    /// <summary>
    /// Pre-calculated display total in customer's selected currency.
    /// Properly rounded using ICurrencyService.
    /// </summary>
    public decimal DisplayTotal { get; init; }

    /// <summary>
    /// Pre-calculated display subtotal in customer's selected currency.
    /// </summary>
    public decimal DisplaySubTotal { get; init; }

    /// <summary>
    /// Pre-calculated display shipping in customer's selected currency.
    /// </summary>
    public decimal DisplayShipping { get; init; }

    /// <summary>
    /// Pre-calculated display tax in customer's selected currency.
    /// </summary>
    public decimal DisplayTax { get; init; }

    /// <summary>
    /// Pre-calculated display discount in customer's selected currency.
    /// </summary>
    public decimal DisplayDiscount { get; init; }

    // Tax-inclusive display (when DisplayPricesIncTax setting is enabled)

    /// <summary>
    /// Whether prices are displayed including tax.
    /// </summary>
    public bool DisplayPricesIncTax { get; init; }

    /// <summary>
    /// Subtotal including tax in display currency (for tax-inclusive display).
    /// </summary>
    public decimal TaxInclusiveDisplaySubTotal { get; init; }

    /// <summary>
    /// Discount including tax in display currency (for tax-inclusive display).
    /// </summary>
    public decimal TaxInclusiveDisplayDiscount { get; init; }

    /// <summary>
    /// Formatted subtotal including tax in display currency.
    /// </summary>
    public string? FormattedTaxInclusiveDisplaySubTotal { get; init; }

    /// <summary>
    /// Tax included message (e.g., "Including £10.17 in taxes").
    /// </summary>
    public string? TaxIncludedMessage { get; init; }

    /// <summary>
    /// Address lookup configuration for checkout UI.
    /// </summary>
    public AddressLookupClientConfigDto? AddressLookup { get; init; }

    /// <summary>
    /// Pre-built express checkout configuration to avoid redundant API call.
    /// </summary>
    public ExpressCheckoutConfigDto? ExpressCheckoutConfig { get; init; }

    /// <summary>
    /// Whether the store is running in Simple Mode.
    /// </summary>
    public bool IsSimpleMode { get; init; }

    /// <summary>
    /// Whether all sellable items in the basket are digital (no shipping required).
    /// </summary>
    public bool IsDigitalOnly { get; init; }

    /// <summary>
    /// Canonical checkout state snapshot for hydrating the compiled checkout frontend without extra round-trips.
    /// </summary>
    public CheckoutStateDto? InitialState { get; init; }

    /// <summary>
    /// Non-post-purchase upsell suggestions for the order confirmation page.
    /// </summary>
    public List<UpsellSuggestionDto> ConfirmationUpsells { get; init; } = [];

    /// <summary>
    /// Optional banner notice shown when the shopper arrived via an abandoned-cart recovery link.
    /// </summary>
    public string? RecoveryNotice { get; init; }

    /// <summary>
    /// Optional warnings (price updates / unavailable items) shown after restoring a recovered basket.
    /// </summary>
    public List<string> RecoveryWarnings { get; init; } = [];

    /// <summary>
    /// Resolved storefront culture code (e.g., "en-US", "da-DK", "de-DE") for localized checkout rendering (P4.3).
    /// </summary>
    public string Culture { get; init; } = "en";

    /// <summary>
    /// Localized checkout UI string bundle resolved from Umbraco Dictionary / built-in defaults (P4.3).
    /// </summary>
    public Dictionary<string, string> LocalizedStrings { get; init; } = [];

    /// <summary>
    /// Active store key (e.g. "default", "uk", "eu") propagated as <c>X-Merchello-Store</c> by checkout frontend API calls.
    /// </summary>
    public string? StoreKey { get; init; }

    /// <summary>
    /// Base home URL for the active store (e.g. "/" or "/uk/").
    /// </summary>
    public string StoreHomeUrl { get; init; } = "/";

    /// <summary>
    /// Base checkout URL for the active store (e.g. "/checkout" or "/uk/checkout").
    /// </summary>
    public string CheckoutBaseUrl { get; init; } = "/checkout";

    /// <summary>
    /// Logical Razor layout view name for checkout pages (defaults to "Checkout/_Layout",
    /// automatically upgraded to "Checkout/{storeKey}/_Layout" when a store-specific override exists).
    /// </summary>
    public string LayoutViewName { get; init; } = "Checkout/_Layout";

    /// <summary>
    /// Whether the address of this page holds a token that still works. Tracking scripts send the page address on, and
    /// whoever reads their reports could use the link. So the layout loads no analytics and no custom script then.
    /// </summary>
    public virtual bool HasTokenInAddress { get; init; }
}
