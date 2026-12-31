using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Helpers;

namespace Merchello.Core.Shared.Models;

public class MerchelloSettings
{
    /// <summary>
    /// When true, enables integrated checkout route hijacking via CheckoutContentFinder (/checkout/*).
    /// Set false for headless installs that provide their own checkout frontend/routing.
    /// Default: true
    /// </summary>
    public bool EnableCheckout { get; set; } = true;

    /// <summary>
    /// When true, enables integrated product route hijacking via ProductContentFinder.
    /// Set false for headless installs that provide their own product rendering/routing.
    /// Default: true
    /// </summary>
    public bool EnableProductRendering { get; set; } = true;

    /// <summary>
    /// When true, seeds sample data (products, warehouses, customers, invoices) on startup.
    /// Essential items like data types are always installed regardless of this setting.
    /// Default: false
    /// </summary>
    public bool InstallSeedData { get; set; }

    /// <summary>
    /// Prefix for invoice numbers (e.g., "INV-")
    /// </summary>
    public string InvoiceNumberPrefix { get; set; } = "INV-";

    /// <summary>
    /// Optional customizable invoice number template supporting tokens
    /// {Prefix}, {Seq}, {Seq:D6}, {Year}, {Month}, {Day}, {StoreKey}.
    /// Null uses the legacy "{InvoiceNumberPrefix}{Seq:D4}" format.
    /// </summary>
    public string? InvoiceNumberTemplate { get; set; }

    /// <summary>
    /// Controls order/line tax rounding behavior (Default = legacy Merchello 2.x per-line rounding).
    /// </summary>
    public OrderRoundingMode OrderRoundingMode { get; set; } = OrderRoundingMode.Default;

    /// <summary>
    /// Controls how conflicting non-combinable discounts are resolved on a basket (Priority vs BestDiscountWins).
    /// </summary>
    public DiscountSelectionMode DiscountSelectionMode { get; set; } = DiscountSelectionMode.Priority;

    /// <summary>
    /// Controls whether tax is resolved from destination or warehouse/store origin address.
    /// </summary>
    public TaxCalculationSource TaxCalculationSource { get; set; } = TaxCalculationSource.Destination;

    /// <summary>
    /// Display/input unit system for Backoffice weights and dimensions (DB always stores Metric).
    /// </summary>
    public MeasurementSystem MeasurementSystem { get; set; } = MeasurementSystem.Metric;

    /// <summary>
    /// When true, freezes basket line item unit prices for <see cref="PriceFreezeDurationMinutes"/>.
    /// </summary>
    public bool FreezeBasketPrices { get; set; }

    /// <summary>
    /// Duration in minutes for which frozen basket prices remain locked (default 1440 = 24 hours).
    /// </summary>
    public int PriceFreezeDurationMinutes { get; set; } = 1440;

    /// <summary>
    /// Store identity and contact information.
    /// </summary>
    public StoreSettings Store { get; set; } = new();

    /// <summary>
    /// Cookie policy settings for storefront and checkout cookies.
    /// Configure SameSite = None (requires HTTPS) when hosting a cross-site headless SPA.
    /// </summary>
    public StorefrontCookieSettings Cookies { get; set; } = new();

    /// <summary>
    /// Opt-in reverse-proxy forwarded-header settings (<c>Merchello:ReverseProxy</c>)
    /// so rate limiting and store resolution observe real client IPs behind trusted proxies.
    /// </summary>
    public ReverseProxySettings ReverseProxy { get; set; } = new();

    /// <summary>
    /// Default store currency code (ISO 4217), e.g., "GBP", "USD", "EUR".
    /// Used for displaying prices in the admin UI and as the default for transactions.
    /// </summary>
    public string StoreCurrencyCode { get; set; } = "USD";

    /// <summary>
    /// Default shipping country code (ISO 3166-1 alpha-2) for the storefront.
    /// Used when no customer preference is set. Falls back to "US" if not configured.
    /// Example: "GB", "US"
    /// </summary>
    public string? DefaultShippingCountry { get; set; }

    /// <summary>
    /// When true, storefront prices are displayed including applicable tax (VAT/GST).
    /// Tax is calculated based on the customer's shipping country using TaxGroup rates.
    /// Products remain stored as NET prices in the database.
    /// Default: false (prices displayed excluding tax)
    /// </summary>
    public bool DisplayPricesIncTax { get; set; }

    /// <summary>
    /// When true, catalog base product prices are stored tax-inclusive (gross VAT/GST, P4.1) and tax is backed out.
    /// Default: false (NET exclusive catalog pricing).
    /// </summary>
    public bool PricesIncludeTax { get; set; }

    /// <summary>
    /// When true, configured shipping option prices already include tax (gross shipping, P4.1) and shipping tax is backed out.
    /// Default: false.
    /// </summary>
    public bool ShippingPricesIncludeTax { get; set; }

    /// <summary>
    /// When true alongside <see cref="PricesIncludeTax"/>, strips home-country VAT and recalculates destination VAT for cross-border orders.
    /// Default: false.
    /// </summary>
    public bool EnableCrossBorderDynamicVat { get; set; }

    /// <summary>
    /// Optional ISO-2 home tax country code used to determine embedded home VAT rate under gross pricing.
    /// Falls back to <see cref="DefaultShippingCountry"/> when null.
    /// </summary>
    public string? HomeTaxCountryCode { get; set; }

    /// <summary>
    /// When true, shows stock counts on product pages (e.g., "In Stock (50 available)").
    /// When false, shows only status (e.g., "In Stock" or "Out of Stock").
    /// Default: false
    /// </summary>
    public bool ShowStockLevels { get; set; }

    /// <summary>
    /// Gets the currency symbol derived from the StoreCurrencyCode.
    /// </summary>
    public string CurrencySymbol => GetCurrencySymbol(StoreCurrencyCode);

    private static string GetCurrencySymbol(string currencyCode)
        => CurrencySymbolHelper.GetSymbol(currencyCode);

    /// <summary>
    /// Default midpoint rounding strategy for monetary calculations.
    /// AwayFromZero is the most common for commerce (e.g., 2.5 rounds to 3).
    /// ToEven is "banker's rounding" (e.g., 2.5 rounds to 2, 3.5 rounds to 4).
    /// </summary>
    public MidpointRounding DefaultRounding { get; set; } = MidpointRounding.AwayFromZero;

    /// <summary>
    /// Fully qualified type name or key of custom order grouping strategy.
    /// Leave null/empty to use default warehouse-based grouping.
    /// Can be specified as:
    /// - Strategy key: "vendor-grouping"
    /// - Fully qualified type name: "MyCompany.Commerce.VendorGroupingStrategy, MyCompany.Commerce"
    /// </summary>
    public string? OrderGroupingStrategy { get; set; }

    /// <summary>
    /// Strategy for auto-selecting shipping options during checkout initialization.
    /// Values: "cheapest" (default), "fastest", "cheapest-then-fastest".
    /// </summary>
    public string ShippingAutoSelectStrategy { get; set; } = "cheapest";

    /// <summary>
    /// How many seconds one carrier (FedEx, UPS, DHL, EasyPost, Shipmondo or your own live-rate provider) gets to answer a
    /// rate or delivery date request during checkout. Raise it when a carrier account needs longer, for example an EasyPost
    /// account with many carriers. 1 to 30. Default: 10
    /// </summary>
    public int CarrierQuoteTimeoutSeconds { get; set; } = 10;

    /// <summary>
    /// Available option type aliases for product options.
    /// These define what kind of attribute the option represents.
    /// Examples: "colour", "size", "material", "pattern"
    /// </summary>
    public string[] OptionTypeAliases { get; set; } = ["colour", "size", "material", "pattern"];

    /// <summary>
    /// Available option UI aliases that control how options are displayed to customers.
    /// - "dropdown": Standard select dropdown
    /// - "colour": Color swatches with hex values
    /// - "image": Image/media selection for each value
    /// - "checkbox": Multiple selection checkboxes
    /// - "radiobutton": Single selection radio buttons
    /// </summary>
    public string[] OptionUiAliases { get; set; } = ["dropdown", "colour", "image", "checkbox", "radiobutton"];

    /// <summary>
    /// Maximum number of options allowed per product (default: 5).
    /// Higher values can result in exponential variant generation.
    /// </summary>
    public int MaxProductOptions { get; set; } = 5;

    /// <summary>
    /// Maximum number of values allowed per option (default: 20).
    /// </summary>
    public int MaxOptionValuesPerOption { get; set; } = 20;

    /// <summary>
    /// Stock quantity threshold for "low stock" status (default: 5).
    /// Products with stock at or below this value (but greater than 0) are considered low stock.
    /// Used in product listing filters, stock alerts, and inventory management.
    /// </summary>
    public int LowStockThreshold { get; set; } = 5;

    /// <summary>
    /// The DataType key (GUID) for the Product Description rich text editor.
    /// This DataType can be configured in Settings > Data Types.
    /// If null or not found, a default DataType will be created on startup.
    /// </summary>
    public Guid? ProductDescriptionDataTypeKey { get; set; }

    /// <summary>
    /// Virtual path prefixes to search for product views.
    /// Views are discovered from files and compiled RCLs.
    /// Default: ["~/Views/Products/"]
    /// </summary>
    public string[] ProductViewLocations { get; set; } = ["~/Views/Products/"];

    /// <summary>
    /// Default member group for customers who create accounts during checkout.
    /// The group will be created automatically if it doesn't exist.
    /// Default: "MerchelloCustomer"
    /// </summary>
    public string DefaultMemberGroup { get; set; } = "MerchelloCustomer";

    /// <summary>
    /// Member type alias used when creating members during checkout.
    /// Default: "Member" (Umbraco's default member type)
    /// </summary>
    public string DefaultMemberTypeAlias { get; set; } = "Member";

    // Digital Products

    /// <summary>
    /// Secret key for HMAC-signing download tokens. Must be at least 32 characters.
    /// Generate with: new Guid().ToString("N") + new Guid().ToString("N")
    /// </summary>
    public string DownloadTokenSecret { get; set; } = string.Empty;

    /// <summary>
    /// Optional secret key for HMAC-signing persistent guest order status URLs (<c>/checkout/order-status/{token}</c>).
    /// Must be at least 32 characters if configured. When omitted, Merchello automatically uses a persistent
    /// store-scoped signing key stored in the database so order status links work across restarts and clusters.
    /// </summary>
    public string OrderStatusTokenSecret { get; set; } = string.Empty;

    /// <summary>
    /// Default number of days download links remain valid. 0 = never expires.
    /// Products can override this per-product.
    /// </summary>
    public int DefaultDownloadLinkExpiryDays { get; set; } = 30;

    /// <summary>
    /// Default maximum downloads per link. 0 = unlimited.
    /// Products can override this per-product.
    /// </summary>
    public int DefaultMaxDownloadsPerLink { get; set; } = 0;
}
