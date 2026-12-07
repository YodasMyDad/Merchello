namespace Merchello.Core.DataSync;

public class DataSyncSettings
{
    public int WorkerIntervalSeconds { get; set; } = 10;
    public int StaleRunTimeoutMinutes { get; set; } = 120;
    public int SessionRetentionHours { get; set; } = 48;
    public int RunRetentionDays { get; set; } = 90;
    public int ArtifactRetentionDays { get; set; } = 30;
    public int MaxCsvBytes { get; set; } = 50 * 1024 * 1024;
    public int MaxValidationIssuesReturned { get; set; } = 2000;
    public int ImageDownloadTimeoutSeconds { get; set; } = 30;
    public int MaxImageRedirects { get; set; } = 5;
    public int MaxImageBytes { get; set; } = 20 * 1024 * 1024;
    public string ArtifactStoragePath { get; set; } = "App_Data/DataSync";
    public string MediaImportRootFolderName { get; set; } = "Products";
    public string ShopifyApiVersion { get; set; } = "2025-10";
}
