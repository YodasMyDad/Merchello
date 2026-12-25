namespace Merchello.Core.Seo.Dtos;

public class UrlRedirectCsvImportResultDto
{
    public int CreatedCount { get; set; }
    public int UpdatedCount { get; set; }
    public int SkippedCount { get; set; }
    public int ErrorCount { get; set; }

    /// <summary>
    /// Rows that were not reached because the import stopped. The counts above are saved.
    /// Importing the same file again finishes it.
    /// </summary>
    public int NotProcessedCount { get; set; }

    public List<string> Errors { get; set; } = [];
}
