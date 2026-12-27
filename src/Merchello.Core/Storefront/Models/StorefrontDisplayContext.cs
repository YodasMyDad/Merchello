namespace Merchello.Core.Storefront.Models;

/// <summary>
/// Complete display context for storefront pricing.
/// Combines currency conversion and tax-inclusive display settings.
/// </summary>
/// <param name="CurrencyCode">Customer's selected currency code (e.g., "USD")</param>
/// <param name="CurrencySymbol">Currency symbol for display (e.g., "$")</param>
/// <param name="DecimalPlaces">Number of decimal places for this currency</param>
/// <param name="ExchangeRate">Exchange rate from store currency to customer currency</param>
/// <param name="StoreCurrencyCode">Store's base currency code (e.g., "GBP")</param>
/// <param name="DisplayPricesIncTax">Whether to display prices including tax</param>
/// <param name="TaxCountryCode">Customer's country code for tax rate lookup</param>
/// <param name="TaxRegionCode">Customer's region code for tax rate lookup (optional)</param>
/// <param name="IsShippingTaxable">Whether shipping is taxable</param>
/// <param name="ShippingTaxRate">Shipping tax rate percentage from provider, or null if rate requires full calculation</param>
/// <param name="ShippingTaxMode">Shipping tax mode resolved by the active tax provider</param>
public record StorefrontDisplayContext(
    string CurrencyCode,
    string CurrencySymbol,
    int DecimalPlaces,
    decimal ExchangeRate,
    string StoreCurrencyCode,
    bool DisplayPricesIncTax,
    string TaxCountryCode,
    string? TaxRegionCode,
    bool IsShippingTaxable = true,
    decimal? ShippingTaxRate = null,
    Tax.Providers.Models.ShippingTaxMode ShippingTaxMode = Tax.Providers.Models.ShippingTaxMode.ProviderCalculated)
{
    /// <summary>
    /// Whether catalog prices are stored tax-inclusive (gross).
    /// </summary>
    public bool CatalogPricesIncludeTax { get; init; }

    /// <summary>
    /// Whether shipping rates are stored tax-inclusive (gross).
    /// </summary>
    public bool ShippingPricesIncludeTax { get; init; }

    /// <summary>
    /// Set for a tax exempt order: the country whose tax is inside prices that include tax. That tax comes off,
    /// whatever the rate at <see cref="TaxCountryCode"/> is.
    /// </summary>
    public string? HomeTaxCountryCode { get; init; }

    /// <summary>
    /// Set when cross-border dynamic VAT is on: the country whose tax is inside prices that include tax. Checkout takes
    /// that tax out and puts the tax of <see cref="TaxCountryCode"/> in, so prices are shown that way too.
    /// </summary>
    public string? CrossBorderHomeTaxCountryCode { get; init; }

    /// <summary>
    /// The home tax rate inside delivery prices when checkout replaces it. Null when nothing is replaced, or when the
    /// rate depends on the goods in the basket.
    /// </summary>
    public decimal? CrossBorderHomeShippingTaxRate { get; init; }

    /// <summary>
    /// Whether the active checkout buyer is tax-exempt (e.g. authenticated B2B VAT-exempt account).
    /// When true and <see cref="ShippingPricesIncludeTax"/> is true, embedded home VAT is stripped from displayed shipping options.
    /// </summary>
    public bool IsTaxExempt { get; init; }

    /// <summary>
    /// The home tax rate embedded in gross shipping prices, used to strip VAT for tax-exempt buyers even on domestic orders.
    /// </summary>
    public decimal? HomeShippingTaxRate { get; init; }

    public StorefrontDisplayContext(
        string CurrencyCode,
        string CurrencySymbol,
        int DecimalPlaces,
        decimal ExchangeRate,
        string StoreCurrencyCode,
        bool DisplayPricesIncTax,
        string TaxCountryCode,
        string? TaxRegionCode,
        bool IsShippingTaxable,
        decimal? ShippingTaxRate,
        Tax.Providers.Models.ShippingTaxMode ShippingTaxMode,
        bool CatalogPricesIncludeTax,
        bool ShippingPricesIncludeTax = false)
        : this(
            CurrencyCode,
            CurrencySymbol,
            DecimalPlaces,
            ExchangeRate,
            StoreCurrencyCode,
            DisplayPricesIncTax,
            TaxCountryCode,
            TaxRegionCode,
            IsShippingTaxable,
            ShippingTaxRate,
            ShippingTaxMode)
    {
        this.CatalogPricesIncludeTax = CatalogPricesIncludeTax;
        this.ShippingPricesIncludeTax = ShippingPricesIncludeTax;
    }
}
