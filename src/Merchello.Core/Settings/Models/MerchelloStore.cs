using System.ComponentModel.DataAnnotations.Schema;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Settings.Models;

/// <summary>
/// Persisted store-scoped configuration. Uses a singleton store key for now.
/// </summary>
public class MerchelloStore
{
    /// <summary>
    /// Internal marker indicating whether this instance was loaded from a persisted DB row
    /// rather than synthesized in-memory before initial save.
    /// </summary>
    [NotMapped]
    internal bool IsPersistedInDatabase { get; set; }

    /// <summary>
    /// Tells a cached copy that was read before the last settings change from one that was read after it.
    /// </summary>
    [NotMapped]
    internal long CacheGeneration { get; set; }

    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public string StoreKey { get; set; } = "default";

    public string DisplayName { get; set; } = string.Empty;

    public bool IsDefault { get; set; }

    public bool IsActive { get; set; } = true;

    public int SortOrder { get; set; }

    public bool RestrictCatalogToAssignedProducts { get; set; }

    public bool RestrictWarehousesToAssigned { get; set; }

    public List<Guid> AllowedUserGroupKeys { get; set; } = [];

    public StoreMode StoreMode { get; set; } = StoreMode.Simple;

    public Guid? DefaultWarehouseId { get; set; }

    public bool SetupCompleted { get; set; }

    public DateTime? SetupCompletedUtc { get; set; }

    public bool GettingStartedDismissed { get; set; }

    public string? StoreCurrencyCode { get; set; }

    public string? DefaultShippingCountry { get; set; }

    public string InvoiceNumberPrefix { get; set; } = "INV-";

    public string? InvoiceNumberTemplate { get; set; }

    public OrderRoundingMode OrderRoundingMode { get; set; } = OrderRoundingMode.Default;

    public DiscountSelectionMode DiscountSelectionMode { get; set; } = DiscountSelectionMode.Priority;

    public TaxCalculationSource TaxCalculationSource { get; set; } = TaxCalculationSource.Destination;

    public MeasurementSystem MeasurementSystem { get; set; } = MeasurementSystem.Metric;

    public bool FreezeBasketPrices { get; set; }

    public int PriceFreezeDurationMinutes { get; set; } = 1440;

    public bool DisplayPricesIncTax { get; set; }

    public bool PricesIncludeTax { get; set; }

    public bool ShippingPricesIncludeTax { get; set; }

    public bool EnableCrossBorderDynamicVat { get; set; }

    public string? HomeTaxCountryCode { get; set; }

    public bool ShowStockLevels { get; set; }

    public int LowStockThreshold { get; set; } = 5;

    public string StoreName { get; set; } = string.Empty;

    public string? StoreEmail { get; set; }

    public string? StorePhone { get; set; }

    public Guid? StoreLogoMediaKey { get; set; }

    public string? StoreWebsiteUrl { get; set; }

    public string StoreAddress { get; set; } = string.Empty;

    public MerchelloStoreUcpSettings Ucp { get; set; } = new();

    public MerchelloStoreInvoiceRemindersSettings InvoiceReminders { get; set; } = new();

    public MerchelloStorePoliciesSettings Policies { get; set; } = new();

    public MerchelloStoreCheckoutSettings Checkout { get; set; } = new();

    public MerchelloStoreAbandonedCheckoutSettings AbandonedCheckout { get; set; } = new();

    public MerchelloStoreEmailSettings Email { get; set; } = new();

    public MerchelloStoreMcpSettings Mcp { get; set; } = new();

    public MerchelloStoreReviewsSettings Reviews { get; set; } = new();

    public MerchelloStoreReturnsSettings Returns { get; set; } = new();

    public MerchelloStoreBackInStockSettings BackInStock { get; set; } = new();

    /// <summary>
    /// When true, Public Headless Storefront Catalog API endpoints require a valid X-Merchello-Api-Key header (P5.4).
    /// Defaults to false so public headless storefronts work out of the box.
    /// </summary>
    public bool HeadlessCatalogRequireApiKey { get; set; }

    /// <summary>
    /// Auto-generated persistent HMAC signing secret used for persistent guest order status URLs
    /// when <c>Merchello:OrderStatusTokenSecret</c> is not configured in appsettings.json.
    /// Never exposed in public/backoffice DTOs or ConfigSync exports.
    /// </summary>
    public string? OrderStatusSigningSecret { get; set; }

    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;

    public DateTime DateUpdatedUtc { get; set; } = DateTime.UtcNow;

    public ICollection<MerchelloStoreDomain> Domains { get; set; } = [];

    public ICollection<MerchelloStoreProduct> StoreProducts { get; set; } = [];

    public ICollection<MerchelloStoreWarehouse> StoreWarehouses { get; set; } = [];
}
