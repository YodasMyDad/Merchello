using Merchello.Core.Settings.Models;

namespace Merchello.Core.ConfigSync.Dtos;

/// <summary>
/// Exported non-secret store configuration section (zero PII, zero API secrets) (P6.1).
/// </summary>
public class StoreConfigSettingsSnapshotDto : ConfigSyncSectionDto
{
    public string StoreKey { get; set; } = "default";
    public string? DisplayName { get; set; }

    /// <summary><c>null</c> means that the source has none, and leaves the target alone.</summary>
    public string? StoreCurrencyCode { get; set; } = "USD";

    /// <summary><c>null</c> means that the source has none, and leaves the target alone.</summary>
    public string? DefaultShippingCountry { get; set; } = "US";

    public bool DisplayPricesIncTax { get; set; }
    public bool PricesIncludeTax { get; set; }
    public bool ShippingPricesIncludeTax { get; set; }
    public bool FreezeBasketPrices { get; set; }
    public int? PriceFreezeDurationMinutes { get; set; }
    public bool? EnableCrossBorderDynamicVat { get; set; }
    public string? HomeTaxCountryCode { get; set; }
    public bool ShowStockLevels { get; set; }
    public int LowStockThreshold { get; set; } = 5;
    public string InvoiceNumberPrefix { get; set; } = "INV-";
    public string? InvoiceNumberTemplate { get; set; }
    public string OrderRoundingMode { get; set; } = "Default";
    public string? DiscountSelectionMode { get; set; }
    public string TaxCalculationSource { get; set; } = "Destination";
    public string MeasurementSystem { get; set; } = "Metric";
    public string? StoreMode { get; set; }
    public bool? HeadlessCatalogRequireApiKey { get; set; }
    public MerchelloStoreCheckoutSettings? Checkout { get; set; }
    public MerchelloStorePoliciesSettings? Policies { get; set; }
    public MerchelloStoreAbandonedCheckoutSettings? AbandonedCheckout { get; set; }
    public MerchelloStoreInvoiceRemindersSettings? InvoiceReminders { get; set; }
    public MerchelloStoreReviewsSettings? Reviews { get; set; }
    public MerchelloStoreReturnsSettings? Returns { get; set; }
    public MerchelloStoreBackInStockSettings? BackInStock { get; set; }
    public StoreConfigEmailBrandingSnapshotDto? EmailBranding { get; set; }
}
