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

    /// <summary>
    /// Whether the product prices of this store include tax. Null when the file has no products.
    /// </summary>
    public bool? StorePricesIncludeTax { get; set; }
    public decimal? CustomerLinkRatePercent { get; set; }
    public int AutoCreateCustomerCount { get; set; }
    public int BlankEmailCustomerCount { get; set; }
    public decimal? ProductLineItemLinkRatePercent { get; set; }
    public int SkuMatchedLineItemCount { get; set; }
    public int LegacyTitleMatchedLineItemCount { get; set; }
    public int UnmatchedHistoricalLineItemCount { get; set; }
    public string? DetectedOrderTaxMode { get; set; }

    /// <summary>Orders with tax whose prices include that tax.</summary>
    public int TaxInclusiveOrderCount { get; set; }

    /// <summary>Orders with tax that comes on top of their prices.</summary>
    public int TaxExclusiveOrderCount { get; set; }

    /// <summary>Orders without tax.</summary>
    public int UntaxedOrderCount { get; set; }
    public int FxDriftOrderCount { get; set; }
    public List<string> OpenUnfulfilledPaidOrders { get; set; } = [];
    public string? OrderNumberRange { get; set; }
    public List<string> Warnings { get; set; } = [];

    /// <summary>
    /// Existing values that are cleared by blank cells, by column. This only happens when the import is started with
    /// <see cref="CommitDataSyncSessionDto.ClearBlankValues"/> and <see cref="ClearFingerprint"/>.
    /// </summary>
    public List<DataSyncValuesToClearDto> ValuesToClear { get; set; } = [];

    /// <summary>
    /// Existing rates, pictures and variants that the file does not list, by kind. They are removed under the same
    /// condition as <see cref="ValuesToClear"/>.
    /// </summary>
    public List<DataSyncRecordsToRemoveDto> RecordsToRemove { get; set; } = [];

    /// <summary>
    /// Identifies exactly the records, fields and old values behind the two lists above. Send it back when a person
    /// confirms them.
    /// </summary>
    public string ClearFingerprint { get; set; } = string.Empty;

    /// <summary>
    /// The entries behind <see cref="ClearFingerprint"/>. Internal, so they are not stored with the session or sent out.
    /// </summary>
    internal IReadOnlyCollection<string> LossKeys { get; set; } = [];
    public List<string> HistoricalSafetyGuarantees { get; set; } = [];
}
