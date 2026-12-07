namespace Merchello.Core.ProductFeeds.Dtos;

public class ProductFeedAttributeDescriptorDto
{
    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool IsRepeatable { get; set; }
}
