using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="StageStoreSetupTool"/>.
/// </summary>
public sealed record StageStoreSetupArgs(
    [property: Description("Store name (required).")]
    string StoreName,
    [property: Description("3-letter ISO store currency code (e.g. 'USD', 'GBP', 'EUR').")]
    string StoreCurrencyCode,
    [property: Description("2-letter ISO default shipping country code (e.g. 'US', 'GB', 'DE').")]
    string DefaultShippingCountry,
    [property: Description("Store mode: 'simple' or 'advanced'. Defaults to 'simple'.")]
    string StoreMode = "simple",
    [property: Description("Optional store contact email.")]
    string? StoreEmail = null,
    [property: Description("Whether storefront prices include tax. Defaults to false.")]
    bool DisplayPricesIncTax = false,
    [property: Description("Whether to configure an initial tax group. Defaults to true.")]
    bool ConfigureTax = true,
    [property: Description("Initial tax group name. Defaults to 'Standard Tax'.")]
    string TaxGroupName = "Standard Tax",
    [property: Description("Initial tax rate percentage (0-100). Defaults to 0.")]
    decimal TaxRate = 0m,
    [property: Description("Whether shipping is taxable. Defaults to false.")]
    bool IsShippingTaxable = false,
    [property: Description("Optional initial warehouse/location name.")]
    string? WarehouseName = null,
    [property: Description("Shipping region mode: 'domestic', 'worldwide', or 'custom'. Defaults to 'domestic'.")]
    string ShippingRegionMode = "domestic",
    [property: Description("Whether to install sample catalog data when enabled in host config. Defaults to false.")]
    bool InstallSampleData = false,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
