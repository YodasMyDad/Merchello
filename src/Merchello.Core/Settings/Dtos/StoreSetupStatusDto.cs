namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Snapshot of store onboarding status, defaults, and Getting Started checklist progress.
/// </summary>
public class StoreSetupStatusDto
{
    public bool SetupCompleted { get; set; }

    public DateTime? SetupCompletedUtc { get; set; }

    public bool GettingStartedDismissed { get; set; }

    public string StoreMode { get; set; } = "simple";

    public bool IsSimpleMode { get; set; } = true;

    public Guid? DefaultWarehouseId { get; set; }

    public string StoreName { get; set; } = string.Empty;

    public string? StoreEmail { get; set; }

    public string? StorePhone { get; set; }

    public string? StoreWebsiteUrl { get; set; }

    public string StoreAddress { get; set; } = string.Empty;

    public string StoreCurrencyCode { get; set; } = "USD";

    public string CurrencySymbol { get; set; } = "$";

    public string? DefaultShippingCountry { get; set; }

    public bool DisplayPricesIncTax { get; set; }

    public bool? IsShippingTaxable { get; set; }

    public bool IsCurrencyLocked { get; set; }

    public bool SeedDataEnabled { get; set; }

    public bool SeedDataInstalled { get; set; }

    public int WarehouseCount { get; set; }

    public int ProductCount { get; set; }

    public int TaxGroupCount { get; set; }

    public int ShippingOptionCount { get; set; }

    public bool HasLivePaymentProvider { get; set; }

    public List<string> AvailablePaymentProviders { get; set; } = [];

    public List<SetupChecklistItemDto> Checklist { get; set; } = [];

    /// <summary>
    /// Detected starter storefront kit status, or null when no starter kit contributor is registered.
    /// </summary>
    public StarterKitSetupStatusDto? StarterKit { get; set; }
}
