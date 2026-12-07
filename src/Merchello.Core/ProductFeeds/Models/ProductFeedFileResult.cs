namespace Merchello.Core.ProductFeeds.Models;

public class ProductFeedFileResult
{
    public string? FilePath { get; set; }
    public string? InlineContent { get; set; }
    public string ContentType { get; set; } = "application/xml; charset=utf-8";
    public string FileExtension { get; set; } = "xml";
    public string FileName { get; set; } = string.Empty;
}
