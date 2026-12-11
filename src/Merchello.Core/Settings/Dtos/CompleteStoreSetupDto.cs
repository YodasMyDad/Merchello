namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Request payload for completing the backoffice store setup wizard.
/// </summary>
public class CompleteStoreSetupDto
{
    /// <summary>
    /// Selected store mode ("simple" or "advanced"). Defaults to "simple".
    /// </summary>
    public string StoreMode { get; set; } = "simple";

    public string StoreName { get; set; } = string.Empty;

    public string? StoreEmail { get; set; }

    public string? StorePhone { get; set; }

    public string? StoreWebsiteUrl { get; set; }

    public string? StoreAddress { get; set; }

    public string StoreCurrencyCode { get; set; } = "USD";

    public string DefaultShippingCountry { get; set; } = "US";

    public bool DisplayPricesIncTax { get; set; } = true;

    public bool ConfigureTax { get; set; } = true;

    public string TaxGroupName { get; set; } = "Standard Tax";

    public decimal TaxRate { get; set; }

    public bool IsShippingTaxable { get; set; }

    public string? WarehouseName { get; set; }

    public string? WarehouseCode { get; set; }

    public string? SupplierName { get; set; }

    public string? ShipFromAddressOne { get; set; }

    public string? ShipFromTownCity { get; set; }

    public string? ShipFromRegionCode { get; set; }

    public string? ShipFromPostalCode { get; set; }

    public string? ShipFromCountryCode { get; set; }

    /// <summary>
    /// Shipping destination scope: "domestic", "worldwide", or "custom".
    /// </summary>
    public string ShippingRegionMode { get; set; } = "domestic";

    /// <summary>
    /// ISO 3166-1 alpha-2 country codes when ShippingRegionMode is "custom".
    /// </summary>
    public List<string> ShippingCountryCodes { get; set; } = [];

    /// <summary>
    /// Starter shipping rates to configure on the primary location/warehouse.
    /// </summary>
    public List<SetupShippingOptionDto> ShippingOptions { get; set; } = [];

    /// <summary>
    /// When true (and enabled via Merchello:InstallSeedData on an empty catalog),
    /// installs mode-appropriate sample data after setup completes.
    /// </summary>
    public bool InstallSampleData { get; set; }

    /// <summary>
    /// When true and a starter storefront kit contributor is registered, installs starter storefront content
    /// (such as document types, templates, and pages) after store setup and optional sample data seeding complete.
    /// </summary>
    public bool InstallStarterKit { get; set; }
}
