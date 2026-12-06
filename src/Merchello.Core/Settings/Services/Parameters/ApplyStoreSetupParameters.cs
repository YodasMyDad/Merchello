using Merchello.Core.Settings.Models;

namespace Merchello.Core.Settings.Services.Parameters;

/// <summary>
/// Parameters for persisting store settings and setup state during initial store setup.
/// </summary>
public class ApplyStoreSetupParameters
{
    public StoreMode StoreMode { get; set; } = StoreMode.Simple;

    public Guid? DefaultWarehouseId { get; set; }

    public string StoreName { get; set; } = "Acme Store";

    public string? StoreEmail { get; set; }

    public string? StorePhone { get; set; }

    public string? StoreWebsiteUrl { get; set; }

    public string StoreAddress { get; set; } = string.Empty;

    public string StoreCurrencyCode { get; set; } = "USD";

    public string? DefaultShippingCountry { get; set; }

    public bool DisplayPricesIncTax { get; set; } = true;

    public bool ShowStockLevels { get; set; } = true;

    public int LowStockThreshold { get; set; } = 5;

    public string? InvoiceNumberPrefix { get; set; }
}
