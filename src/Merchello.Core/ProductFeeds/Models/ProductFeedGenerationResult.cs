namespace Merchello.Core.ProductFeeds.Models;

public class ProductFeedGenerationResult
{
    private string _content = string.Empty;

    /// <summary>
    /// Raw generated feed content (XML, JSONL, JSON, CSV, or TSV).
    /// </summary>
    public string Content
    {
        get => _content;
        set => _content = value ?? string.Empty;
    }

    /// <summary>
    /// Legacy alias for <see cref="Content"/> kept for backwards compatibility with Google XML callers and tests.
    /// </summary>
    public string Xml
    {
        get => _content;
        set => _content = value ?? string.Empty;
    }

    public string Format { get; set; } = Constants.ProductFeedFormats.Xml;
    public string ContentType { get; set; } = "application/xml; charset=utf-8";
    public string FileExtension { get; set; } = "xml";
    public int ItemCount { get; set; }
    public List<string> Warnings { get; set; } = [];
    public List<ProductFeedGeneratedItem> Items { get; set; } = [];
    public List<ProductFeedPromotionDefinition> ReferencedPromotions { get; set; } = [];
}