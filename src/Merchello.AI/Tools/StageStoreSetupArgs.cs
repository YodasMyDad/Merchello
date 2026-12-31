using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="StageStoreSetupTool"/>.
/// </summary>
/// <remarks>
/// A value that is left out must not become a change, but the properties cannot say that something was left out. So each
/// optional value is also kept as it was given: in the arguments of the assistant, or with an object initializer. A value
/// of the constructor counts as given when it is not the default.
/// </remarks>
public sealed record StageStoreSetupArgs(
    string StoreName,
    string StoreCurrencyCode,
    string DefaultShippingCountry,
    string StoreMode = StageStoreSetupArgs.DefaultStoreMode,
    string? StoreEmail = null,
    bool DisplayPricesIncTax = false,
    bool ConfigureTax = true,
    string TaxGroupName = StageStoreSetupArgs.DefaultTaxGroupName,
    decimal TaxRate = 0m,
    bool IsShippingTaxable = false,
    string? WarehouseName = null,
    string ShippingRegionMode = StageStoreSetupArgs.DefaultShippingRegionMode,
    bool InstallSampleData = false,
    string? StoreKey = null)
{
    private const string DefaultStoreMode = "simple";
    private const string DefaultTaxGroupName = "Standard Tax";
    private const string DefaultShippingRegionMode = "domestic";

    private readonly string? _storeMode = StoreMode == DefaultStoreMode ? null : StoreMode;
    private readonly bool? _displayPricesIncTax = DisplayPricesIncTax ? true : null;
    private readonly bool? _configureTax = ConfigureTax ? null : false;
    private readonly string? _taxGroupName = TaxGroupName == DefaultTaxGroupName ? null : TaxGroupName;
    private readonly decimal? _taxRate = TaxRate == 0m ? null : TaxRate;
    private readonly bool? _isShippingTaxable = IsShippingTaxable ? true : null;
    private readonly string? _shippingRegionMode = ShippingRegionMode == DefaultShippingRegionMode ? null : ShippingRegionMode;
    private readonly bool? _installSampleData = InstallSampleData ? true : null;

    // Used for the arguments of the assistant: only the values it gave are set
    [JsonConstructor]
    private StageStoreSetupArgs(string storeName, string storeCurrencyCode, string defaultShippingCountry)
        : this(storeName, storeCurrencyCode, defaultShippingCountry, StoreMode: DefaultStoreMode)
    {
    }

    [Description("Store name (required).")]
    public string StoreName { get; init; } = StoreName;

    [Description("3-letter ISO store currency code (e.g. 'USD', 'GBP', 'EUR').")]
    public string StoreCurrencyCode { get; init; } = StoreCurrencyCode;

    [Description("2-letter ISO default shipping country code (e.g. 'US', 'GB', 'DE').")]
    public string DefaultShippingCountry { get; init; } = DefaultShippingCountry;

    [Description("Store mode: 'simple' or 'advanced'. Leave out to keep the current mode.")]
    public string StoreMode { get => _storeMode ?? DefaultStoreMode; init => _storeMode = value; }

    [Description("Optional store contact email.")]
    public string? StoreEmail { get; init; } = StoreEmail;

    [Description("Whether storefront prices include tax. Leave out to keep the current setting.")]
    public bool DisplayPricesIncTax { get => _displayPricesIncTax ?? false; init => _displayPricesIncTax = value; }

    [Description("Whether to configure an initial tax group when the store has none. Defaults to true.")]
    public bool ConfigureTax { get => _configureTax ?? true; init => _configureTax = value; }

    [Description("Initial tax group name. Defaults to 'Standard Tax'.")]
    public string TaxGroupName { get => _taxGroupName ?? DefaultTaxGroupName; init => _taxGroupName = value; }

    [Description("Initial tax rate percentage (0-100). Defaults to 0.")]
    public decimal TaxRate { get => _taxRate ?? 0m; init => _taxRate = value; }

    [Description("Whether shipping is taxable. Leave out to keep the current setting.")]
    public bool IsShippingTaxable { get => _isShippingTaxable ?? false; init => _isShippingTaxable = value; }

    [Description("Optional initial warehouse/location name.")]
    public string? WarehouseName { get; init; } = WarehouseName;

    [Description("Shipping region mode: 'domestic', 'worldwide', or 'custom'. Defaults to 'domestic'.")]
    public string ShippingRegionMode { get => _shippingRegionMode ?? DefaultShippingRegionMode; init => _shippingRegionMode = value; }

    [Description("Whether to install sample catalog data when enabled in host config. Defaults to false.")]
    public bool InstallSampleData { get => _installSampleData ?? false; init => _installSampleData = value; }

    [Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    public string? StoreKey { get; init; } = StoreKey;

    /// <summary>
    /// The values that were given, without the store key. Null stands for a value that was left out.
    /// </summary>
    internal object GetGivenValues() => new
    {
        StoreName,
        StoreCurrencyCode,
        DefaultShippingCountry,
        StoreMode = _storeMode,
        StoreEmail,
        DisplayPricesIncTax = _displayPricesIncTax,
        ConfigureTax = _configureTax,
        TaxGroupName = _taxGroupName,
        TaxRate = _taxRate,
        IsShippingTaxable = _isShippingTaxable,
        WarehouseName,
        ShippingRegionMode = _shippingRegionMode,
        InstallSampleData = _installSampleData
    };
}
