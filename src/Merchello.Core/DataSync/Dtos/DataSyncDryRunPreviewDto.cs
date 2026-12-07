using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Dtos;

public class DataSyncDryRunPreviewDto
{
    public DataSyncEntityType EntityType { get; set; }
    public int WillCreateCount { get; set; }
    public int WillUpdateCount { get; set; }
    public int WillSkipCount { get; set; }
    public int VariantCount { get; set; }
    public int ImagesToDownloadCount { get; set; }
    public int BodyHtmlImagesToLocalizeCount { get; set; }
    public List<string> NewProductTypes { get; set; } = [];
    public List<string> NewCollections { get; set; } = [];
    public List<string> NewTaxGroups { get; set; } = [];
    public List<string> DetectedLocations { get; set; } = [];
    public List<DataSyncUrlPreviewDto> SampleUrlPreviews { get; set; } = [];
    public List<DataSyncPricePreviewDto> SamplePricePreviews { get; set; } = [];
    public decimal? CustomerLinkRatePercent { get; set; }
    public int AutoCreateCustomerCount { get; set; }
    public int BlankEmailCustomerCount { get; set; }
    public decimal? ProductLineItemLinkRatePercent { get; set; }
    public int SkuMatchedLineItemCount { get; set; }
    public int LegacyTitleMatchedLineItemCount { get; set; }
    public int UnmatchedHistoricalLineItemCount { get; set; }
    public string? DetectedOrderTaxMode { get; set; }
    public int FxDriftOrderCount { get; set; }
    public List<string> OpenUnfulfilledPaidOrders { get; set; } = [];
    public string? OrderNumberRange { get; set; }
    public List<string> Warnings { get; set; } = [];
    public List<string> HistoricalSafetyGuarantees { get; set; } = [];
}
