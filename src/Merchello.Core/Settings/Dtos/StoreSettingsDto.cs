using Merchello.Core.Discounts.Models;
using Merchello.Core.Settings.Models;

namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Store settings exposed to the admin UI
/// </summary>
public class StoreSettingsDto
{
    /// <summary>
    /// Store currency code (ISO 4217), e.g., "GBP", "USD", "EUR"
    /// </summary>
    public string CurrencyCode { get; set; } = string.Empty;

    /// <summary>
    /// Store currency symbol, e.g., "£", "$", "€"
    /// </summary>
    public string CurrencySymbol { get; set; } = string.Empty;

    /// <summary>
    /// Default shipping country code (ISO 3166-1 alpha-2), e.g., "GB", "US".
    /// </summary>
    public string? DefaultShippingCountry { get; set; }

    /// <summary>
    /// Store mode identifier ("simple" or "advanced").
    /// </summary>
    public string StoreMode { get; set; } = "simple";

    /// <summary>
    /// True when the store is operating in Simple (single-location) mode.
    /// </summary>
    public bool IsSimpleMode { get; set; } = true;

    /// <summary>
    /// Managed default warehouse ID used in Simple Mode.
    /// </summary>
    public Guid? DefaultWarehouseId { get; set; }

    /// <summary>
    /// True once initial backoffice store setup has been completed or auto-detected for an existing store.
    /// </summary>
    public bool SetupCompleted { get; set; }

    /// <summary>
    /// Invoice number prefix, e.g., "INV-"
    /// </summary>
    public string InvoiceNumberPrefix { get; set; } = string.Empty;

    /// <summary>
    /// Optional customizable invoice number template.
    /// </summary>
    public string? InvoiceNumberTemplate { get; set; }

    /// <summary>
    /// Measurement system for Backoffice weight/dimension display and inputs.
    /// </summary>
    public MeasurementSystem MeasurementSystem { get; set; } = MeasurementSystem.Metric;

    /// <summary>
    /// Order/line tax rounding mode.
    /// </summary>
    public OrderRoundingMode OrderRoundingMode { get; set; } = OrderRoundingMode.Default;

    /// <summary>
    /// Controls how conflicting non-combinable discounts are resolved (Priority vs BestDiscountWins).
    /// </summary>
    public DiscountSelectionMode DiscountSelectionMode { get; set; } = DiscountSelectionMode.Priority;

    /// <summary>
    /// Tax calculation source (Destination or Origin).
    /// </summary>
    public TaxCalculationSource TaxCalculationSource { get; set; } = TaxCalculationSource.Destination;

    /// <summary>
    /// Whether catalog prices include tax (gross pricing, P4.1).
    /// </summary>
    public bool PricesIncludeTax { get; set; }

    /// <summary>
    /// Whether shipping rates include tax (gross shipping, P4.1).
    /// </summary>
    public bool ShippingPricesIncludeTax { get; set; }

    /// <summary>
    /// Whether cross-border dynamic VAT adjustment is enabled under gross pricing.
    /// </summary>
    public bool EnableCrossBorderDynamicVat { get; set; }

    /// <summary>
    /// Optional ISO-2 home tax country code used for gross pricing VAT extraction.
    /// </summary>
    public string? HomeTaxCountryCode { get; set; }

    /// <summary>
    /// Whether basket line-item price freezing is enabled.
    /// </summary>
    public bool FreezeBasketPrices { get; set; }

    /// <summary>
    /// Basket price freeze duration in minutes.
    /// </summary>
    public int PriceFreezeDurationMinutes { get; set; } = 1440;

    /// <summary>
    /// Stock threshold below which items are considered "low stock".
    /// Products with stock at or below this value (but greater than 0) display a warning badge.
    /// </summary>
    public int LowStockThreshold { get; set; } = 5;

    /// <summary>
    /// Default length for auto-generated discount codes.
    /// </summary>
    public int DiscountCodeLength { get; set; } = 8;

    /// <summary>
    /// Default priority for newly created discounts.
    /// Lower numbers = higher priority.
    /// </summary>
    public int DefaultDiscountPriority { get; set; } = 1000;

    /// <summary>
    /// Default number of items per page in list views.
    /// </summary>
    public int DefaultPaginationPageSize { get; set; } = 50;

    /// <summary>
    /// Quick-select refund amount percentages shown in the refund modal.
    /// E.g., [50] shows a "50%" button, [25, 50, 75] shows three buttons.
    /// </summary>
    public int[] RefundQuickAmountPercentages { get; set; } = [50];
}
