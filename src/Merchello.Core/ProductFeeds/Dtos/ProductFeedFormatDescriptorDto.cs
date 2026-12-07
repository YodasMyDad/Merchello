namespace Merchello.Core.ProductFeeds.Dtos;

public class ProductFeedFormatDescriptorDto
{
    public string Alias { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Extension { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public bool SupportsGzip { get; set; } = true;
    public string? Description { get; set; }
}
