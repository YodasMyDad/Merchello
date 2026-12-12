namespace Merchello.Core.DataSync.Dtos;

public class DataSyncRunSummaryDto
{
    public int CreatedCount { get; set; }
    public int UpdatedCount { get; set; }
    public int SkippedCount { get; set; }
    public int FailedCount { get; set; }
    public int ImagesDownloadedCount { get; set; }
    public int ImagesReusedCount { get; set; }
    public int BodyHtmlImagesLocalizedCount { get; set; }
    public int AddressesSavedCount { get; set; }
    public int LineItemsLinkedBySkuCount { get; set; }
    public int LineItemsLinkedByTitleCount { get; set; }
    public int LineItemsHistoricalSnapshotCount { get; set; }
    public int RedirectEntriesCount { get; set; }
    public int RevertedRecordCount { get; set; }

    /// <summary>
    /// Records of a reverted import that could NOT be rolled back (updates without a stored before-image,
    /// or created records that were kept because they gained history after the import).
    /// </summary>
    public int NotRevertedRecordCount { get; set; }
    public string? VerificationMessage { get; set; }
}
