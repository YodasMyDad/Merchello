using Merchello.Core.Discounts.Models;
using Merchello.Core.Settings.Models;

namespace Merchello.Core.Settings.Dtos;

public class StoreConfigurationStorePanelDto
{
    public string InvoiceNumberPrefix { get; set; } = "INV-";

    public string? InvoiceNumberTemplate { get; set; }

    public OrderRoundingMode OrderRoundingMode { get; set; } = OrderRoundingMode.Default;

    public DiscountSelectionMode DiscountSelectionMode { get; set; } = DiscountSelectionMode.Priority;

    public TaxCalculationSource TaxCalculationSource { get; set; } = TaxCalculationSource.Destination;

    public MeasurementSystem MeasurementSystem { get; set; } = MeasurementSystem.Metric;

    public bool FreezeBasketPrices { get; set; }

    public int PriceFreezeDurationMinutes { get; set; } = 1440;

    public string Name { get; set; } = string.Empty;

    public string? Email { get; set; }

    public string? Phone { get; set; }

    public string? WebsiteUrl { get; set; }

    public string Address { get; set; } = string.Empty;

    public string? TaxRegistrationNumber { get; set; }

    public string? DocumentFooterNotes { get; set; }

    public Guid? LogoMediaKey { get; set; }

    public string? LogoUrl { get; set; }

    public bool DisplayPricesIncTax { get; set; }

    public bool PricesIncludeTax { get; set; }

    public bool ShippingPricesIncludeTax { get; set; }

    public bool EnableCrossBorderDynamicVat { get; set; }

    public string? HomeTaxCountryCode { get; set; }

    public bool ShowStockLevels { get; set; }

    public int LowStockThreshold { get; set; } = 5;

    public string StoreCurrencyCode { get; set; } = "USD";

    public string? DefaultShippingCountry { get; set; }

    public bool IsCurrencyLocked { get; set; }

    public string StoreMode { get; set; } = "simple";

    public Guid? DefaultWarehouseId { get; set; }

    public bool SetupCompleted { get; set; }
}
