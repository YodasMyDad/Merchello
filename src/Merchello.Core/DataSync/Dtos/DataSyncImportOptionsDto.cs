using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Dtos;

public class DataSyncImportOptionsDto
{
    public DataSyncUpdateMode UpdateMode { get; set; } = DataSyncUpdateMode.CreateAndUpdate;

    // Tax options
    public DataSyncTaxPriceMode TaxPriceMode { get; set; } = DataSyncTaxPriceMode.AutoDetect;
    public decimal? SourceTaxRatePercent { get; set; }
    public Guid? DefaultTaxGroupId { get; set; }

    // Product URL & Media options
    public DataSyncUrlMode UrlMode { get; set; } = DataSyncUrlMode.PreserveSourcePrefix;
    public string UrlPrefix { get; set; } = "products";
    public bool AllowUrlChangeOnUpdate { get; set; }
    public bool LocalizeBodyHtmlImages { get; set; } = true;
    public bool ContinueOnImageFailure { get; set; } = true;
    public bool NormalizeOptionValues { get; set; }
    public bool CreateMissingProductTypes { get; set; } = true;
    public bool CreateMissingCollections { get; set; } = true;

    // Warehouse & Inventory options
    public Guid? DefaultWarehouseId { get; set; }
    public Dictionary<string, Guid> LocationWarehouseMap { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DataSyncInventoryStockSource InventoryStockSource { get; set; } = DataSyncInventoryStockSource.Available;

    // Shipping options
    /// <summary>
    /// Adds the imported destinations to warehouses that only ship to a list of places. Off by default: importing a rate
    /// does not say that a warehouse ships there. Never changes a warehouse that ships everywhere.
    /// </summary>
    public bool SyncWarehouseServiceRegions { get; set; }
    public bool CreateMissingWarehouses { get; set; }

    // Reviews options
    public bool LocalizeReviewPhotos { get; set; } = true;

    // Customer & Order options
    public DataSyncMissingEmailPolicy MissingEmailPolicy { get; set; } = DataSyncMissingEmailPolicy.SynthesizePlaceholder;
    public DataSyncPaymentReconciliationMode PaymentReconciliationMode { get; set; } = DataSyncPaymentReconciliationMode.TrustSourceFinancialStatus;
    public bool PreserveInvoiceNumbers { get; set; } = true;
    public string? InvoiceNumberPrefixOverride { get; set; }
    public bool BackfillLineItemCostFromProduct { get; set; } = true;
    public bool SuppressNotifications { get; set; } = true;

    // Enabled hygiene auto-fix codes
    public List<string> EnabledAutoFixes { get; set; } = [];
}
